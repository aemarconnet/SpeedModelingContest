using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Smc.Core.Sealing;

namespace Smc.Core.Events
{
    /// <summary>A key part's measurements when the event was prepared (DESIGN.md 4.2).</summary>
    public sealed class KeyMetrics
    {
        public double MassG { get; set; }
        public double VolumeMm3 { get; set; }
        public string Material { get; set; } = "";
        public double[] GyrationMm { get; set; } = new double[3];

        /// <summary>
        /// What differs between the prepared measurements and a fresh load of the same key,
        /// beyond <paramref name="relativeTolerance"/> (default 0.001%, a tenth of Tier 1's limit).
        /// </summary>
        public static List<string> Compare(KeyMetrics prepared, KeyMetrics now, double relativeTolerance = 1e-5)
        {
            var inv = CultureInfo.InvariantCulture;
            var problems = new List<string>();
            if (Differs(prepared.VolumeMm3, now.VolumeMm3, relativeTolerance))
                problems.Add(string.Format(inv, "volume {0:F3} mm3 here, {1:F3} mm3 when prepared", now.VolumeMm3, prepared.VolumeMm3));
            if (Differs(prepared.MassG, now.MassG, relativeTolerance))
                problems.Add(string.Format(inv, "mass {0:F4} g here, {1:F4} g when prepared", now.MassG, prepared.MassG));
            if (!string.Equals(prepared.Material, now.Material, StringComparison.OrdinalIgnoreCase))
                problems.Add("material '" + now.Material + "' here, '" + prepared.Material + "' when prepared");
            return problems;
        }

        private static bool Differs(double a, double b, double tolerance) =>
            Math.Abs(a - b) > tolerance * Math.Max(Math.Abs(a), Math.Abs(b));
    }

    /// <summary>event.sealed: what only an unlocked station may know (DESIGN.md 4.2).</summary>
    public sealed class EventSecrets
    {
        public int Schema { get; set; } = 1;

        /// <summary>Base64, 32 bytes: signs station-to-host requests (DESIGN.md 11).</summary>
        public string NetworkKey { get; set; } = "";

        public List<KeyMetrics> Stages { get; set; } = new List<KeyMetrics>();

        /// <summary><see cref="EventConfig.SettingsText"/> as prepared: event.json must still say the same.</summary>
        public string Settings { get; set; } = "";

        /// <summary>SHA-256 (hex) of the part template; empty if the event has none.</summary>
        public string TemplateSha256 { get; set; } = "";

        public DateTime PreparedUtc { get; set; }

        /// <summary>App and SolidWorks versions that prepared it.</summary>
        public string PreparedWith { get; set; } = "";
    }

    /// <summary>
    /// An event folder, plain or sealed (DESIGN.md 4.2). A sealed event must be unlocked with
    /// the admin password before its drawings and keys can be read; they are decrypted to
    /// memory only. The derived keys live in this object and nowhere else.
    /// </summary>
    public sealed class EventPackage
    {
        private SealKeys? keys;

        private EventPackage(EventConfig config)
        {
            Config = config;
        }

        public EventConfig Config { get; }
        public bool IsSealed => Config.IsSealed;
        public bool IsUnlocked => !IsSealed || keys != null;

        /// <summary>The sealed secrets once unlocked; null for a plain event.</summary>
        public EventSecrets? Secrets { get; private set; }

        public static EventPackage Load(string folder) => new EventPackage(EventConfig.Load(folder));

        /// <summary>
        /// Checks the password (about 0.4 s: call it off the UI thread) and, if it is right,
        /// opens every sealed file to prove nothing was changed. False for a wrong password;
        /// <see cref="SealException"/> if the package was tampered with.
        /// </summary>
        public bool Unlock(string password)
        {
            if (!IsSealed) return true;
            var k = Derive(password);
            if (!k.Matches(Config.AdminPasswordCheck)) return false;
            OpenWith(k);
            return true;
        }

        // ---------------------------------------------------------------- the unlock file

        /// <summary>
        /// event.unlock: the file keys, so stations open the event without the password (agreed
        /// with Alex 2026-11-11). Staff actions still need the password: the file can't pass
        /// <see cref="CheckPassword"/>. Anyone with the folder and the know-how could decrypt the
        /// drawings and keys with it; File &gt; Open still can't.
        /// </summary>
        public const string UnlockFileName = "event.unlock";

        public bool HasUnlockFile => IsSealed && File.Exists(Config.Resolve(UnlockFileName));

        /// <summary>
        /// Opens the event with its unlock file, if it has one (off the UI thread: it checks every
        /// sealed file). False if there is none, or it doesn't fit this event (prepared again);
        /// then the password is needed. <see cref="SealException"/> if the event was tampered with.
        /// </summary>
        public bool UnlockWithFile()
        {
            if (!IsSealed) return true;
            if (!HasUnlockFile) return false;
            SealKeys k;
            try
            {
                var file = JsonConvert.DeserializeObject<UnlockFile>(File.ReadAllText(Config.Resolve(UnlockFileName)));
                if (file == null || file.EventId != Config.EventId) return false;
                k = SealKeys.FromFileKeys(Convert.FromBase64String(file.Keys));
            }
            catch (Exception ex) when (ex is JsonException || ex is FormatException || ex is SealException || ex is IOException)
            {
                Log.Warn(UnlockFileName + " can't be read: " + ex.Message);
                return false;
            }
            try
            {
                // The secrets file is the first thing opened: a wrong key fails there, before any check of the parts.
                Seal.OpenFile(k, Label(Config.EventId, "event"), Config.Resolve(EventConfig.SecretsFileName));
            }
            catch (SealException)
            {
                Log.Warn(UnlockFileName + " doesn't open this event (prepared again?): the password is needed");
                return false;
            }
            OpenWith(k);
            return true;
        }

        /// <summary>Writes the unlock file into the event folder (an unlocked sealed event).</summary>
        public void SaveUnlockFile()
        {
            if (!IsSealed) return;
            File.WriteAllText(Config.Resolve(UnlockFileName), UnlockFileText());
        }

        /// <summary>The unlock file's contents, for a host that sends its exam to a joining PC (DESIGN.md 11.3).</summary>
        public string UnlockFileText()
        {
            RequireUnlocked();
            if (!IsSealed) throw new InvalidOperationException("A plain event has no unlock file.");
            return JsonConvert.SerializeObject(new UnlockFile { EventId = Config.EventId, Keys = Convert.ToBase64String(keys!.ExportFileKeys()) }, Formatting.Indented);
        }

        /// <summary>
        /// What a joining PC must prove it can compute from the event password before the host
        /// sends it the exam (DESIGN.md 11.3). The host has it from its open keys; it opens nothing.
        /// </summary>
        public byte[] JoinSecret()
        {
            RequireUnlocked();
            if (!IsSealed) throw new InvalidOperationException("A plain event has no password.");
            return JoinSecret(keys!);
        }

        /// <summary>The same value from the password as staff type it on the joining PC (about 0.4 s).</summary>
        public static byte[] JoinSecret(string password, byte[] salt, int iterations) =>
            JoinSecret(SealKeys.Derive(password ?? "", salt, iterations));

        private static byte[] JoinSecret(SealKeys k)
        {
            using (var h = new HMACSHA256(k.ExportFileKeys()))
                return h.ComputeHash(Encoding.ASCII.GetBytes("smc join password v1"));
        }

        /// <summary>Removes the unlock file: stations ask for the password again.</summary>
        public void DeleteUnlockFile()
        {
            var path = Config.Resolve(UnlockFileName);
            if (File.Exists(path)) File.Delete(path);
        }

        private sealed class UnlockFile
        {
            public int V { get; set; } = 1;
            public string Note { get; set; } = "Opens this event's sealed files without the password. Staff actions still need the password. Delete this file to ask for the password at start.";
            public string EventId { get; set; } = "";
            public string Keys { get; set; } = "";
        }

        private void OpenWith(SealKeys k)
        {
            var text = Encoding.UTF8.GetString(Seal.OpenFile(k, Label(Config.EventId, "event"), Config.Resolve(EventConfig.SecretsFileName)));
            var secrets = JsonConvert.DeserializeObject<EventSecrets>(text) ?? throw new SealException(EventConfig.SecretsFileName + " is empty.");
            var changed = SettingsChanges(secrets.Settings, Config.SettingsText());
            if (changed.Count > 0)
                throw new SealException(EventConfig.FileName + " was changed after the event was prepared (" + string.Join(", ", changed) +
                    "). Put back the original " + EventConfig.FileName + ", or prepare the event again.");
            if (secrets.Stages.Count != Config.Stages.Count)
                throw new SealException(EventConfig.SecretsFileName + " has " + secrets.Stages.Count + " key(s) for " + Config.Stages.Count + " part(s).");
            var template = Config.TemplatePath;
            if ((template == null) != (secrets.TemplateSha256.Length == 0) || (template != null && Sha256Hex(File.ReadAllBytes(template)) != secrets.TemplateSha256))
                throw new SealException("The part template was changed after the event was prepared.");
            for (var i = 0; i < Config.Stages.Count; i++)
            {
                Seal.OpenFile(k, Label(Config.EventId, "drawing", i), Config.Resolve(Config.Stages[i].Drawing));
                Seal.OpenFile(k, Label(Config.EventId, "key", i), Config.Resolve(Config.Stages[i].Key));
            }
            keys = k;
            Secrets = secrets;
        }

        /// <summary>For staff actions on an unlocked station (quit, abort): is this the event's password?</summary>
        public bool CheckPassword(string password) => !IsSealed || Derive(password).Matches(Config.AdminPasswordCheck);

        /// <summary>
        /// Signs station-to-host requests (DESIGN.md 11) and salts shared contact hashes
        /// (DESIGN.md 10): the sealed event's secret network key. A plain event (a rehearsal) has
        /// none, so one is derived from its ID: anyone can compute it, which is fine for a rehearsal.
        /// </summary>
        public byte[] NetworkKey
        {
            get
            {
                RequireUnlocked();
                if (IsSealed) return Convert.FromBase64String(Secrets!.NetworkKey);
                using (var sha = SHA256.Create())
                    return sha.ComputeHash(Encoding.UTF8.GetBytes("smc plain network key\n" + Config.EventId));
            }
        }

        /// <summary>A contact key's hash as shared registries hold it, never the contact itself.</summary>
        public string ContactHash(string contactKey) => ContactKey.Hash(contactKey, Convert.ToBase64String(NetworkKey));

        /// <summary>
        /// Encrypts a delivery package (DESIGN.md 10) with the event keys, bound to
        /// <paramref name="label"/>. A plain event's packages stay as they are.
        /// </summary>
        public byte[] SealBytes(string label, byte[] plain)
        {
            RequireUnlocked();
            return IsSealed ? Seal.Close(keys!, label, plain) : plain;
        }

        /// <summary>Opens what <see cref="SealBytes"/> made. <see cref="SealException"/> if it was changed or isn't this event's.</summary>
        public byte[] OpenBytes(string label, byte[] data)
        {
            RequireUnlocked();
            return IsSealed ? Seal.Open(keys!, label, data) : data;
        }

        private void RequireUnlocked()
        {
            if (!IsUnlocked) throw new InvalidOperationException("The event is sealed; unlock it with the admin password first.");
        }

        /// <summary>Part <paramref name="stage"/>'s drawing (PDF bytes), decrypted to memory.</summary>
        public byte[] ReadDrawing(int stage) => Read("drawing", stage, Config.Stages[stage].Drawing);

        /// <summary>Part <paramref name="stage"/>'s key (SLDPRT bytes), decrypted to memory.</summary>
        public byte[] ReadKey(int stage) => Read("key", stage, Config.Stages[stage].Key);

        /// <summary>What a sealed blob is, bound into its MAC: "expo-2026/key/1".</summary>
        public static string Label(string eventId, string kind, int stage = -1) =>
            eventId + "/" + kind + (stage >= 0 ? "/" + (stage + 1).ToString(CultureInfo.InvariantCulture) : "");

        internal static string Sha256Hex(byte[] data)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>
        /// Settings in the sealed copy that event.json no longer matches. Settings a newer app
        /// added after the event was sealed are not in the sealed copy and are not compared.
        /// </summary>
        public static List<string> SettingsChanges(string sealedSettings, string current)
        {
            var s = JObject.Parse(sealedSettings);
            var c = JObject.Parse(current);
            return s.Properties().Where(p => !EventConfig.StationOptions.Contains(p.Name) && !Covers(p.Value, c[p.Name])).Select(p => p.Name).ToList();
        }

        private static bool Covers(JToken sealedValue, JToken? current)
        {
            if (current == null) return sealedValue.Type == JTokenType.Null;
            if (sealedValue is JObject so)
                return current is JObject co && so.Properties().All(p => Covers(p.Value, co[p.Name]));
            if (sealedValue is JArray sa)
                return current is JArray ca && sa.Count == ca.Count && sa.Zip(ca, Covers).All(ok => ok);
            return JToken.DeepEquals(sealedValue, current);
        }

        private byte[] Read(string kind, int stage, string file)
        {
            var path = Config.Resolve(file);
            if (!IsSealed) return File.ReadAllBytes(path);
            if (keys == null) throw new InvalidOperationException("The event is sealed; unlock it with the admin password first.");
            return Seal.OpenFile(keys, Label(Config.EventId, kind, stage), path);
        }

        private SealKeys Derive(string password) =>
            SealKeys.Derive(password ?? "", Convert.FromBase64String(Config.KdfSalt), Config.KdfIterations);
    }

    /// <summary>What Prepare Event seals (DESIGN.md 13).</summary>
    public sealed class SealRequest
    {
        /// <summary>The rules. Stage drawing/key names and the template name are filled in by the sealer.</summary>
        public EventConfig Settings { get; set; } = new EventConfig();

        public List<byte[]> Drawings { get; set; } = new List<byte[]>();
        public List<byte[]> Keys { get; set; } = new List<byte[]>();
        public List<KeyMetrics> Metrics { get; set; } = new List<KeyMetrics>();
        public string? ReadmePath { get; set; }
        public string? TemplatePath { get; set; }
        public string Password { get; set; } = "";
        public int Iterations { get; set; } = SealKeys.DefaultIterations;
        public string PreparedWith { get; set; } = "";

        /// <summary>Write event.unlock, so stations open without the password (the default since 2026-11-11).</summary>
        public bool OpenWithoutPassword { get; set; } = true;
    }

    /// <summary>Writes a sealed event folder (DESIGN.md 3, 4.2).</summary>
    public static class EventSealer
    {
        public const string ReplacedSuffix = ".replaced-";

        /// <summary>
        /// Writes events\&lt;eventId&gt; in a staging folder, proves it unlocks and decrypts to
        /// the same bytes, then moves it into place. An existing event folder is only replaced
        /// when <paramref name="replace"/> is set, and even then it is renamed, never deleted.
        /// Returns the event folder.
        /// </summary>
        public static string Write(string eventsFolder, SealRequest r, bool replace)
        {
            var id = r.Settings.EventId;
            if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.StartsWith(".", StringComparison.Ordinal))
                throw new ArgumentException("The event ID '" + id + "' can't be used as a folder name.");
            var stages = r.Settings.Stages.Count;
            if (stages == 0) throw new ArgumentException("The event has no parts.");
            if (r.Drawings.Count != stages || r.Keys.Count != stages || r.Metrics.Count != stages)
                throw new ArgumentException("Each part needs a drawing, a key and its measurements.");
            if ((r.Password ?? "").Length < SealKeys.MinPasswordLength)
                throw new ArgumentException("The admin password must be at least " + SealKeys.MinPasswordLength + " characters.");
            if (r.TemplatePath != null && !File.Exists(r.TemplatePath)) throw new FileNotFoundException("Template not found: " + r.TemplatePath);
            if (r.ReadmePath != null && !File.Exists(r.ReadmePath)) throw new FileNotFoundException("README not found: " + r.ReadmePath);

            Directory.CreateDirectory(eventsFolder);
            var target = Path.Combine(Path.GetFullPath(eventsFolder), id);
            if (Directory.Exists(target) && !replace)
                throw new IOException("The event folder " + target + " already exists. Choose another event ID, or replace it.");
            var staging = target + ".preparing";
            if (Directory.Exists(staging)) Directory.Delete(staging, true); // our own leftover
            Directory.CreateDirectory(staging);

            try
            {
                var salt = SealKeys.NewSalt();
                var keys = SealKeys.Derive(r.Password!, salt, r.Iterations);
                var config = r.Settings.Clone();
                config.AdminPasswordCheck = keys.Check;
                config.KdfSalt = Convert.ToBase64String(salt);
                config.KdfIterations = r.Iterations;
                for (var i = 0; i < stages; i++)
                {
                    var n = (i + 1).ToString(CultureInfo.InvariantCulture);
                    config.Stages[i].Drawing = "stage" + n + ".pdf.sealed";
                    config.Stages[i].Key = "stage" + n + ".key.sealed";
                    File.WriteAllBytes(Path.Combine(staging, config.Stages[i].Drawing), Seal.Close(keys, EventPackage.Label(id, "drawing", i), r.Drawings[i]));
                    File.WriteAllBytes(Path.Combine(staging, config.Stages[i].Key), Seal.Close(keys, EventPackage.Label(id, "key", i), r.Keys[i]));
                }
                var templateHash = "";
                config.Template = "";
                if (r.TemplatePath != null)
                {
                    config.Template = "template" + Path.GetExtension(r.TemplatePath).ToLowerInvariant();
                    File.Copy(r.TemplatePath, Path.Combine(staging, config.Template));
                    templateHash = EventPackage.Sha256Hex(File.ReadAllBytes(r.TemplatePath));
                }
                if (r.ReadmePath != null) File.Copy(r.ReadmePath, Path.Combine(staging, "README.TXT"));
                config.Normalize();
                config.Save(staging);

                var secrets = new EventSecrets
                {
                    NetworkKey = Convert.ToBase64String(Seal.Random(32)),
                    Stages = r.Metrics,
                    Settings = config.SettingsText(),
                    TemplateSha256 = templateHash,
                    PreparedUtc = DateTime.UtcNow,
                    PreparedWith = r.PreparedWith,
                };
                File.WriteAllBytes(Path.Combine(staging, EventConfig.SecretsFileName),
                    Seal.Close(keys, EventPackage.Label(id, "event"), Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(secrets, Formatting.Indented))));

                // Prove it: the folder must unlock with the password and give back the same bytes.
                var check = EventPackage.Load(staging);
                if (!check.Unlock(r.Password!)) throw new InvalidOperationException("The sealed event didn't unlock with its own password.");
                for (var i = 0; i < stages; i++)
                {
                    if (!check.ReadDrawing(i).SequenceEqual(r.Drawings[i]) || !check.ReadKey(i).SequenceEqual(r.Keys[i]))
                        throw new InvalidOperationException("Part " + (i + 1) + " didn't decrypt to the original files.");
                }
                if (r.OpenWithoutPassword)
                {
                    check.SaveUnlockFile();
                    if (!EventPackage.Load(staging).UnlockWithFile()) throw new InvalidOperationException("The sealed event didn't open with its own unlock file.");
                }
            }
            catch
            {
                try { Directory.Delete(staging, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }

            if (Directory.Exists(target))
                Delivery.DeliveryPaths.MoveDirectory(target, target + ReplacedSuffix + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
            Delivery.DeliveryPaths.MoveDirectory(staging, target);
            return target;
        }
    }

    /// <summary>
    /// A sealed event's key parts, decrypted to a temp folder only for as long as it takes
    /// SolidWorks to load their bodies into memory (DESIGN.md 4.2); deleted on Dispose. For a
    /// plain event these are simply the key files.
    /// </summary>
    public sealed class TempKeyFiles : IDisposable
    {
        public const string Prefix = "smc-keys-";
        private readonly string? folder;

        private TempKeyFiles(string? folder, IReadOnlyList<string> paths)
        {
            this.folder = folder;
            Paths = paths;
        }

        public IReadOnlyList<string> Paths { get; }

        public static TempKeyFiles Write(EventPackage package)
        {
            var c = package.Config;
            if (!package.IsSealed) return new TempKeyFiles(null, c.Stages.Select(s => c.Resolve(s.Key)).ToList());
            // Random names: SolidWorks shows a file's name as the document title.
            var folder = Path.Combine(Path.GetTempPath(), Prefix + Hex(8));
            Directory.CreateDirectory(folder);
            var paths = new List<string>();
            try
            {
                for (var i = 0; i < c.Stages.Count; i++)
                {
                    var path = Path.Combine(folder, Hex(6) + ".SLDPRT");
                    File.WriteAllBytes(path, package.ReadKey(i));
                    paths.Add(path);
                }
            }
            catch
            {
                Delete(folder);
                throw;
            }
            return new TempKeyFiles(folder, paths);
        }

        /// <summary>Deletes the decrypted keys. An empty folder SolidWorks still holds is left for the next start's sweep.</summary>
        public void Dispose()
        {
            if (folder == null) return;
            if (!Delete(folder)) Log.Warn("Couldn't delete the decrypted keys in " + folder + "; they are removed when the station next starts.");
            else if (Directory.Exists(folder)) Log.Info("Decrypted keys deleted; their empty folder is still in use and goes at the next start.");
        }

        /// <summary>Removes key folders left behind by a crash. Returns how many were removed.</summary>
        public static int SweepLeftovers()
        {
            var removed = 0;
            try
            {
                foreach (var dir in Directory.GetDirectories(Path.GetTempPath(), Prefix + "*"))
                {
                    var hadFiles = Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length > 0;
                    if (Delete(dir) && hadFiles) removed++;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return removed;
        }

        /// <summary>Is this path inside a decrypted-key folder?</summary>
        public static bool IsKeyPath(string path)
        {
            var temp = Path.GetFullPath(Path.GetTempPath());
            var full = Path.GetFullPath(path);
            return full.StartsWith(temp, StringComparison.OrdinalIgnoreCase)
                && full.Substring(temp.Length).TrimStart(Path.DirectorySeparatorChar).StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);
        }

        // True once no file is left. SolidWorks can hold a file for a moment after closing it, and
        // keeps the folder of the last document it opened as its working directory, which locks
        // the (empty) folder itself until it moves on.
        private static bool Delete(string dir)
        {
            for (var attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    if (!Directory.Exists(dir)) return true;
                    foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) File.Delete(file);
                    Directory.Delete(dir, true);
                    return true;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length == 0 && attempt >= 2) return true;
                System.Threading.Thread.Sleep(200);
            }
            return !Directory.Exists(dir) || Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length == 0;
        }

        private static string Hex(int bytes) => BitConverter.ToString(Seal.Random(bytes)).Replace("-", "").ToLowerInvariant();
    }
}
