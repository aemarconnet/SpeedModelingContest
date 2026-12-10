using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Smc.Core.Events;
using Smc.Core.Sealing;

namespace Smc.Core.Delivery
{
    // Joining a host (DESIGN.md 11.3, agreed 2026-11-12): a PC with only the exe finds a host, staff
    // type the host's join code, and the host sends its exam folder.
    //
    //   1. POST /api/v1/join/hello  {clientPub, clientNonce}
    //        -> {session, hostPub, hostNonce, salt, iterations, eventId, eventName}
    //   2. POST /api/v1/join/fetch  {session, proof}      proof = HMAC(S, "client" | transcript)
    //        -> {proof, package}                          proof = HMAC(S, "host" | transcript)
    //
    // K = PBKDF2(join code, salt). The two public keys are an ephemeral ECDH P-256 exchange, and
    // S = HMAC(K, ECDH secret) is new for every exchange. The package is the exam folder as a
    // zip, sealed with keys from the shared secret and bound to the transcript. So the code never
    // travels, a listener can't read the exam (and can't later, even with the code), and each side
    // knows the other holds the code. Because the proofs need the ECDH secret, someone who only
    // listens (plain HTTP on a venue network) can't test guesses against what they recorded
    // (review 2026-12-10: with K alone as the key they could). Wrong proofs are throttled per address.
    //
    // A sealed exam also needs the event password (asked by Alex 2026-11-12: the join code is on
    // the host's leaderboard for all to see). The host's hello gives the exam's KDF salt and rounds
    // (public, in event.json); both sides mix a value derived from the password's keys into the
    // proof key, so the host sends nothing to a PC without the password, and the password never
    // travels. The exam still arrives with its unlock file: the password is typed once, on joining.
    //
    // Limits, accepted for a venue network (closing them takes a PAKE such as SPAKE2, not built):
    // a PC that poses as the host, and is picked on the Join screen, gets one proof made with an
    // ECDH secret it knows. With the join code (public for a sealed exam) it can then test guesses
    // of the event password offline, each costing the exam's key-derivation rounds; a joining PC
    // refuses a host that asks for fewer than MinPasswordIterations. So: a long event password,
    // and staff pick the host by its PC name. For a plain exam the same PC could grind the 40-bit
    // code in GPU-months; the code changes with the host.

    public static class JoinProtocol
    {
        public const string HelloPath = HostApi.Prefix + "join/hello";
        public const string FetchPath = HostApi.Prefix + "join/fetch";
        public const int Iterations = 120_000;
        public const long MaxPackageBytes = 150L * 1024 * 1024;

        /// <summary>Both sides must speak the same one: 3 since the proofs are bound to the ECDH secret (after version 0.5.0).</summary>
        public const int Version = 3;

        /// <summary>
        /// The fewest key-derivation rounds a joining PC accepts for the event password: what
        /// every prepared exam has had. A false host can't ask for a cheaper one to guess against.
        /// </summary>
        public const int MinPasswordIterations = 200_000;

        public sealed class Hello
        {
            public int Protocol { get; set; }
            public string ClientPub { get; set; } = "";
            public string ClientNonce { get; set; } = "";
        }

        public sealed class HelloAnswer
        {
            public int Protocol { get; set; }
            public string Session { get; set; } = "";
            public string HostPub { get; set; } = "";
            public string HostNonce { get; set; } = "";
            public string Salt { get; set; } = "";
            public int Iterations { get; set; }
            public string EventId { get; set; } = "";
            public string EventName { get; set; } = "";
            public string AppVersion { get; set; } = "";

            /// <summary>A sealed exam: the event password is needed too, derived with these (they are in event.json, not secret).</summary>
            public bool NeedsPassword { get; set; }
            public string PasswordSalt { get; set; } = "";
            public int PasswordIterations { get; set; }
        }

        public sealed class Fetch
        {
            public string Session { get; set; } = "";
            public string Proof { get; set; } = "";
        }

        public sealed class FetchAnswer
        {
            public string Proof { get; set; } = "";
            public string Package { get; set; } = "";
        }

        /// <summary>Codes are compared as typed on a phone-style keypad: case and dashes don't matter.</summary>
        public static string Normalize(string code) =>
            new string((code ?? "").ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());

        public static string Shown(string code)
        {
            var c = Normalize(code);
            return c.Length == 8 ? c.Substring(0, 4) + "-" + c.Substring(4) : c;
        }

        internal static byte[] CodeKey(string code, byte[] salt, int iterations)
        {
            using (var kdf = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(Normalize(code)), salt, iterations, HashAlgorithmName.SHA256))
                return kdf.GetBytes(32);
        }

        internal static byte[] Transcript(string clientPub, string clientNonce, HelloAnswer a) =>
            Encoding.UTF8.GetBytes(string.Join("\n", "smc join v3", clientPub, clientNonce, a.HostPub, a.HostNonce, a.Salt,
                a.Iterations.ToString(System.Globalization.CultureInfo.InvariantCulture), a.EventId, a.Session,
                a.NeedsPassword ? "password" : "open", a.PasswordSalt, a.PasswordIterations.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        /// <summary>The key both proofs are made with: the join code, and for a sealed exam the event password as well.</summary>
        internal static byte[] ProofKey(byte[] codeKey, byte[]? passwordSecret)
        {
            if (passwordSecret == null) return codeKey;
            using (var h = new HMACSHA256(codeKey))
                return h.ComputeHash(Encoding.ASCII.GetBytes("smc join proof v2\n").Concat(passwordSecret).ToArray());
        }

        /// <summary>
        /// The key for one exchange's two proofs: the proof key mixed with that exchange's ECDH
        /// secret, which a listener doesn't have. Without it a recorded proof would let anyone
        /// test guesses of the code and the password at home.
        /// </summary>
        internal static byte[] SessionKey(byte[] proofKey, byte[] shared)
        {
            using (var h = new HMACSHA256(proofKey))
                return h.ComputeHash(Encoding.ASCII.GetBytes("smc join session v3\n").Concat(shared).ToArray());
        }

        internal static string Proof(byte[] sessionKey, string who, byte[] transcript)
        {
            using (var h = new HMACSHA256(sessionKey))
                return Convert.ToBase64String(h.ComputeHash(Encoding.UTF8.GetBytes(who + "\n").Concat(transcript).ToArray()));
        }

        /// <summary>The keys that seal the package: from the ECDH secret, bound to this exchange.</summary>
        internal static SealKeys PackageKeys(byte[] shared, byte[] transcript)
        {
            using (var h = new HMACSHA256(shared))
            {
                var enc = h.ComputeHash(Encoding.ASCII.GetBytes("smc join enc v1\n").Concat(transcript).ToArray());
                var mac = h.ComputeHash(Encoding.ASCII.GetBytes("smc join mac v1\n").Concat(transcript).ToArray());
                return SealKeys.FromFileKeys(enc.Concat(mac).ToArray());
            }
        }

        internal static string Label(string eventId) => eventId + "/join";

        internal static ECDiffieHellmanCng NewKey() => new ECDiffieHellmanCng(256)
        {
            KeyDerivationFunction = ECDiffieHellmanKeyDerivationFunction.Hash,
            HashAlgorithm = CngAlgorithm.Sha256,
        };

        internal static string Pub(ECDiffieHellmanCng k) => Convert.ToBase64String(k.PublicKey.ToByteArray());

        internal static byte[] Shared(ECDiffieHellmanCng mine, string theirPub)
        {
            byte[] blob;
            try { blob = Convert.FromBase64String(theirPub ?? ""); }
            catch (FormatException) { throw new SealException("The other side's key isn't valid."); }
            if (blob.Length != 72) throw new SealException("The other side's key isn't valid."); // ECS1 header + two 32-byte coordinates
            try
            {
                using (var theirs = ECDiffieHellmanCngPublicKey.FromByteArray(blob, CngKeyBlobFormat.EccPublicBlob))
                    return mine.DeriveKeyMaterial(theirs);
            }
            catch (CryptographicException) { throw new SealException("The other side's key isn't valid."); }
        }

        internal static bool Same(string a, string b)
        {
            byte[] x, y;
            try { x = Convert.FromBase64String(a ?? ""); y = Convert.FromBase64String(b ?? ""); }
            catch (FormatException) { return false; }
            return Seal.FixedTimeEquals(x, y);
        }

        // ---------------------------------------------------------------- the exam folder as a zip

        /// <summary>
        /// The exam folder as a zip: every file, plus the unlock file so the joined PC opens it by
        /// itself (agreed 2026-11-11/12). Replaced copies and half-made folders stay behind.
        /// </summary>
        public static byte[] PackEvent(EventPackage ev)
        {
            var root = Path.GetFullPath(ev.Config.Folder).TrimEnd('\\', '/');
            using (var ms = new MemoryStream())
            {
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
                {
                    foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    {
                        var rel = file.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/');
                        if (rel.Equals(EventPackage.UnlockFileName, StringComparison.OrdinalIgnoreCase)) continue; // written fresh below
                        using (var s = zip.CreateEntry(rel, CompressionLevel.Optimal).Open())
                        {
                            var bytes = File.ReadAllBytes(file);
                            s.Write(bytes, 0, bytes.Length);
                        }
                    }
                    if (ev.IsSealed)
                        using (var w = new StreamWriter(zip.CreateEntry(EventPackage.UnlockFileName, CompressionLevel.Optimal).Open(), new UTF8Encoding(false)))
                            w.Write(ev.UnlockFileText());
                }
                if (ms.Length > MaxPackageBytes) throw new InvalidOperationException("The exam folder is too large to send (" + ms.Length / (1024 * 1024) + " MB).");
                return ms.ToArray();
            }
        }

        /// <summary>
        /// Unpacks a received exam into <paramref name="eventsFolder"/>\&lt;eventId&gt; and proves it
        /// opens. An existing folder of that ID is kept aside (renamed), never deleted.
        /// </summary>
        public static string UnpackEvent(byte[] zipBytes, string eventId, string eventsFolder)
        {
            if (string.IsNullOrWhiteSpace(eventId) || eventId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || eventId.StartsWith(".", StringComparison.Ordinal))
                throw new InvalidDataException("The host's event ID can't be used as a folder name.");
            Directory.CreateDirectory(eventsFolder);
            var target = Path.Combine(Path.GetFullPath(eventsFolder), eventId);
            var staging = target + ".joining";
            if (Directory.Exists(staging)) Directory.Delete(staging, true); // our own leftover
            Directory.CreateDirectory(staging);
            try
            {
                var stagingRoot = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
                using (var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read))
                {
                    long total = 0;
                    foreach (var e in zip.Entries)
                    {
                        if (e.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                        var path = Path.GetFullPath(Path.Combine(staging, e.FullName.Replace('/', Path.DirectorySeparatorChar)));
                        if (!path.StartsWith(stagingRoot, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The exam package holds a path outside its folder.");
                        total += e.Length;
                        if (total > MaxPackageBytes * 4) throw new InvalidDataException("The exam package is too large.");
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        using (var from = e.Open())
                        using (var to = File.Create(path))
                            from.CopyTo(to);
                    }
                }
                var check = EventPackage.Load(staging);
                if (check.Config.EventId != eventId) throw new InvalidDataException("The exam package is for event '" + check.Config.EventId + "', not '" + eventId + "'.");
                if (check.IsSealed && !check.UnlockWithFile()) throw new InvalidDataException("The exam package doesn't open with its own unlock file.");
            }
            catch
            {
                try { Directory.Delete(staging, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
            if (Directory.Exists(target))
                DeliveryPaths.MoveDirectory(target, target + EventSealer.ReplacedSuffix + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture));
            DeliveryPaths.MoveDirectory(staging, target);
            return target;
        }
    }

    /// <summary>The host's side: answers joining PCs for the exam it runs, behind the join code.</summary>
    public sealed class JoinService
    {
        private const int MaxFailures = 10;
        private const int MaxSessions = 64;
        private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan SessionLife = TimeSpan.FromMinutes(2);

        private readonly EventPackage ev;
        private readonly Func<DateTime> utcNow;
        private readonly int iterations;
        private readonly byte[] salt = Seal.Random(16);
        private readonly byte[] codeKey;
        private readonly byte[] proofKey;
        private readonly object gate = new object();
        private readonly Dictionary<string, Session> sessions = new Dictionary<string, Session>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<DateTime>> failures = new Dictionary<string, List<DateTime>>(StringComparer.Ordinal);

        private sealed class Session
        {
            public ECDiffieHellmanCng Key = null!;
            public JoinProtocol.Hello Hello = null!;
            public JoinProtocol.HelloAnswer Answer = null!;
            public DateTime Made;
        }

        public JoinService(EventPackage ev, string code, Func<DateTime>? utcNow = null, int iterations = JoinProtocol.Iterations)
        {
            this.ev = ev;
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
            this.iterations = iterations;
            Code = JoinProtocol.Normalize(code);
            if (Code.Length < 8) throw new ArgumentException("The join code must be at least 8 letters or digits.");
            codeKey = JoinProtocol.CodeKey(Code, salt, iterations);
            proofKey = JoinProtocol.ProofKey(codeKey, ev.IsSealed ? ev.JoinSecret() : null);
        }

        /// <summary>The code staff type on a joining PC, as the admin panel shows it ("ABCD-EFGH").</summary>
        public string Code { get; }
        public string CodeShown => JoinProtocol.Shown(Code);

        /// <summary>PCs that joined since this host started, for its log and status.</summary>
        public int Joined { get; private set; }

        /// <summary>Raised when a PC has been sent the exam (its address).</summary>
        public event Action<string>? JoinedBy;

        /// <summary>The response for a join route, or null if the request isn't one.</summary>
        public HttpResponseData? Handle(HttpRequestData r)
        {
            var path = r.Path.Split('?')[0];
            if (r.Method != "POST" || (path != JoinProtocol.HelloPath && path != JoinProtocol.FetchPath)) return null;
            try
            {
                return path == JoinProtocol.HelloPath ? Hello(r) : Fetch(r);
            }
            catch (JsonException) { return HttpResponseData.Json(400, new { error = "not a join request" }); }
            catch (SealException ex) { return HttpResponseData.Json(400, new { error = ex.Message }); }
        }

        private HttpResponseData Hello(HttpRequestData r)
        {
            var hello = JsonConvert.DeserializeObject<JoinProtocol.Hello>(Encoding.UTF8.GetString(r.Body));
            if (hello == null || hello.ClientPub.Length == 0 || hello.ClientNonce.Length < 16 || hello.ClientNonce.Length > 64)
                return HttpResponseData.Json(400, new { error = "not a join request" });
            if (hello.Protocol != JoinProtocol.Version)
                return HttpResponseData.Json(400, new { error = "That PC and this host run different app versions (the host has " + AppInfo.Version + "): use the same version on every PC." });
            var now = utcNow();
            lock (gate)
            {
                if (Blocked(r.Remote, now)) return TooMany();
                foreach (var old in sessions.Where(p => now - p.Value.Made > SessionLife).Select(p => p.Key).ToList()) Drop(old);
                if (sessions.Count >= MaxSessions) return HttpResponseData.Json(503, new { error = "The host is busy with other joining PCs: try again in a minute." });
                var key = JoinProtocol.NewKey();
                var answer = new JoinProtocol.HelloAnswer
                {
                    Protocol = JoinProtocol.Version,
                    Session = Convert.ToBase64String(Seal.Random(16)),
                    HostPub = JoinProtocol.Pub(key),
                    HostNonce = Convert.ToBase64String(Seal.Random(16)),
                    Salt = Convert.ToBase64String(salt),
                    Iterations = iterations,
                    EventId = ev.Config.EventId,
                    EventName = ev.Config.Name,
                    AppVersion = AppInfo.Version,
                    NeedsPassword = ev.IsSealed,
                    PasswordSalt = ev.IsSealed ? ev.Config.KdfSalt : "",
                    PasswordIterations = ev.IsSealed ? ev.Config.KdfIterations : 0,
                };
                sessions[answer.Session] = new Session { Key = key, Hello = hello, Answer = answer, Made = now };
                return HttpResponseData.Json(200, answer);
            }
        }

        private HttpResponseData Fetch(HttpRequestData r)
        {
            var fetch = JsonConvert.DeserializeObject<JoinProtocol.Fetch>(Encoding.UTF8.GetString(r.Body));
            if (fetch == null) return HttpResponseData.Json(400, new { error = "not a join request" });
            var now = utcNow();
            Session s;
            lock (gate)
            {
                if (Blocked(r.Remote, now)) return TooMany();
                if (!sessions.TryGetValue(fetch.Session, out s!) || now - s.Made > SessionLife)
                    return HttpResponseData.Json(410, new { error = "That took too long: try joining again." });
                sessions.Remove(fetch.Session); // one try per hello, right or wrong
            }
            try
            {
                var transcript = JoinProtocol.Transcript(s.Hello.ClientPub, s.Hello.ClientNonce, s.Answer);
                var shared = JoinProtocol.Shared(s.Key, s.Hello.ClientPub);
                var sessionKey = JoinProtocol.SessionKey(proofKey, shared);
                if (!JoinProtocol.Same(fetch.Proof, JoinProtocol.Proof(sessionKey, "client", transcript)))
                {
                    var who = Who(r.Remote);
                    lock (gate)
                    {
                        if (!failures.TryGetValue(who, out var list)) failures[who] = list = new List<DateTime>();
                        list.Add(now);
                    }
                    Log.Warn("Join: wrong join code or event password from " + who);
                    return HttpResponseData.Json(401, new { error = ev.IsSealed ? "The join code or the event password isn't right. The join code is under the host's leaderboard." : "That isn't the join code the host shows." });
                }
                var keys = JoinProtocol.PackageKeys(shared, transcript);
                var sealedPackage = Seal.Close(keys, JoinProtocol.Label(ev.Config.EventId), JoinProtocol.PackEvent(ev));
                lock (gate) Joined++;
                Log.Info("Join: sent " + ev.Config.EventId + " to " + Who(r.Remote) + " (" + sealedPackage.Length / 1024 + " KB)");
                JoinedBy?.Invoke(Who(r.Remote));
                return HttpResponseData.Json(200, new JoinProtocol.FetchAnswer
                {
                    Proof = JoinProtocol.Proof(sessionKey, "host", transcript),
                    Package = Convert.ToBase64String(sealedPackage),
                });
            }
            finally
            {
                s.Key.Dispose();
            }
        }

        private static string Who(string remote) => string.IsNullOrEmpty(remote) ? "?" : remote;

        private bool Blocked(string remote, DateTime now)
        {
            if (!failures.TryGetValue(Who(remote), out var list)) return false;
            list.RemoveAll(t => now - t > FailureWindow);
            return list.Count >= MaxFailures;
        }

        private static HttpResponseData TooMany() =>
            HttpResponseData.Json(429, new { error = "Too many wrong tries from this PC: wait a few minutes." });

        private void Drop(string session)
        {
            sessions[session].Key.Dispose();
            sessions.Remove(session);
        }
    }

    /// <summary>What a joining PC learns before it has the code right: which exam the host runs.</summary>
    public sealed class JoinResult
    {
        public string EventFolder { get; set; } = "";
        public string EventId { get; set; } = "";
        public string EventName { get; set; } = "";
        public string HostAppVersion { get; set; } = "";
    }

    public sealed class JoinException : Exception
    {
        public JoinException(string message, bool wrongCode = false) : base(message) { WrongCode = wrongCode; }
        public bool WrongCode { get; }
    }

    /// <summary>The joining PC's side.</summary>
    public static class JoinClient
    {
        /// <summary>As <see cref="JoinAsync"/>, for callers that don't reference System.Net.Http (the app).</summary>
        public static Task<JoinResult> JoinHostAsync(string hostUrl, string code, string password, string eventsFolder) => JoinAsync(hostUrl, code, password, eventsFolder);

        /// <summary>
        /// Joins the host at <paramref name="hostUrl"/> with the code staff typed, and writes its exam
        /// into <paramref name="eventsFolder"/>. <see cref="JoinException"/> says what went wrong in
        /// words for the Join screen.
        /// </summary>
        public static async Task<JoinResult> JoinAsync(string hostUrl, string code, string password, string eventsFolder, HttpMessageHandler? handler = null)
        {
            if (!Uri.TryCreate(hostUrl.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri))
                throw new JoinException("The host address '" + hostUrl + "' isn't valid.");
            if (JoinProtocol.Normalize(code).Length < 8) throw new JoinException("The join code has 8 letters and digits.", wrongCode: true);
            using (var http = handler == null ? new HttpClient() : new HttpClient(handler, false))
            using (var key = JoinProtocol.NewKey())
            {
                http.Timeout = TimeSpan.FromSeconds(120);
                http.DefaultRequestHeaders.ExpectContinue = false;
                var hello = new JoinProtocol.Hello { Protocol = JoinProtocol.Version, ClientPub = JoinProtocol.Pub(key), ClientNonce = Convert.ToBase64String(Seal.Random(16)) };
                var answer = await PostAsync<JoinProtocol.HelloAnswer>(http, new Uri(baseUri, JoinProtocol.HelloPath.TrimStart('/')), hello).ConfigureAwait(false);
                if (answer.Protocol != JoinProtocol.Version)
                    throw new JoinException("The host runs another app version (" + (answer.AppVersion.Length > 0 ? answer.AppVersion : "older") + ") than this PC (" + AppInfo.Version + "): use the same version on every PC.");
                if (answer.Iterations < SealKeys.MinIterations || answer.Iterations > 5_000_000) throw new JoinException("The host's answer isn't valid.");
                byte[] salt;
                try { salt = Convert.FromBase64String(answer.Salt); }
                catch (FormatException) { throw new JoinException("The host's answer isn't valid."); }
                if (salt.Length < 16) throw new JoinException("The host's answer isn't valid.");

                byte[]? passwordSalt = null;
                if (answer.NeedsPassword)
                {
                    if (string.IsNullOrEmpty(password)) throw new JoinException("This exam needs the event password as well as the join code.", wrongCode: true);
                    try { passwordSalt = Convert.FromBase64String(answer.PasswordSalt); }
                    catch (FormatException) { throw new JoinException("The host's answer isn't valid."); }
                    if (passwordSalt.Length < 16 || answer.PasswordIterations > 5_000_000) throw new JoinException("The host's answer isn't valid.");
                    // Fewer rounds would make this PC's proof cheap to guess the password against (see the limits above).
                    if (answer.PasswordIterations < JoinProtocol.MinPasswordIterations)
                        throw new JoinException("That PC asks for a weaker password check than a prepared exam has: it may not be the real host.");
                }

                byte[] shared;
                try { shared = JoinProtocol.Shared(key, answer.HostPub); }
                catch (SealException) { throw new JoinException("The host's answer isn't valid."); }
                var sessionKey = await Task.Run(() => JoinProtocol.SessionKey(JoinProtocol.ProofKey(JoinProtocol.CodeKey(code, salt, answer.Iterations),
                    passwordSalt == null ? null : EventPackage.JoinSecret(password, passwordSalt, answer.PasswordIterations)), shared)).ConfigureAwait(false);
                var transcript = JoinProtocol.Transcript(hello.ClientPub, hello.ClientNonce, answer);
                var fetched = await PostAsync<JoinProtocol.FetchAnswer>(http, new Uri(baseUri, JoinProtocol.FetchPath.TrimStart('/')),
                    new JoinProtocol.Fetch { Session = answer.Session, Proof = JoinProtocol.Proof(sessionKey, "client", transcript) }).ConfigureAwait(false);
                if (!JoinProtocol.Same(fetched.Proof, JoinProtocol.Proof(sessionKey, "host", transcript)))
                    throw new JoinException("That PC didn't prove it knows the join code and the event password: it may not be the real host.");
                try
                {
                    var keys = JoinProtocol.PackageKeys(shared, transcript);
                    var zip = Seal.Open(keys, JoinProtocol.Label(answer.EventId), Convert.FromBase64String(fetched.Package));
                    var folder = JoinProtocol.UnpackEvent(zip, answer.EventId, eventsFolder);
                    return new JoinResult { EventFolder = folder, EventId = answer.EventId, EventName = answer.EventName, HostAppVersion = answer.AppVersion };
                }
                catch (Exception ex) when (ex is SealException || ex is FormatException || ex is InvalidDataException)
                {
                    throw new JoinException("The exam arrived damaged: " + ex.Message);
                }
            }
        }

        private static async Task<T> PostAsync<T>(HttpClient http, Uri uri, object body) where T : class
        {
            HttpResponseMessage response;
            try
            {
                response = await http.PostAsync(uri, new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json")).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException)
            {
                throw new JoinException("The host at " + uri.GetLeftPart(UriPartial.Authority) + " didn't answer: is it still running?");
            }
            using (response)
            {
                var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    var message = "The host answered " + (int)response.StatusCode + ".";
                    try { message = (string?)Newtonsoft.Json.Linq.JObject.Parse(text)["error"] ?? message; } catch (JsonException) { }
                    if ((int)response.StatusCode == 404) message = "That host runs an older version that can't send its exam: update it, or copy the folder.";
                    throw new JoinException(message, wrongCode: (int)response.StatusCode == 401);
                }
                try { return JsonConvert.DeserializeObject<T>(text) ?? throw new JoinException("The host's answer isn't valid."); }
                catch (JsonException) { throw new JoinException("The host's answer isn't valid."); }
            }
        }
    }
}
