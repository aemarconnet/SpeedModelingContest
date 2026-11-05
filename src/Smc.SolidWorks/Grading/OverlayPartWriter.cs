using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using Smc.Core;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Smc.SolidWorks.Grading
{
    /// <summary>
    /// The difference part (macro MakeOverlayPart): COMMON see-through grey,
    /// MISSING (key only) solid key green, EXTRA (part only) solid participant
    /// orange, plus hidden full key and aligned part for reference.
    /// </summary>
    internal static class OverlayPartWriter
    {
        private static readonly double[] Grey = { 0.72, 0.72, 0.72 };
        private static readonly double[] KeyGreen = { 0.13, 0.72, 0.20 };
        private static readonly double[] PartOrange = { 0.95, 0.50, 0.05 };

        /// <summary>Writes the part and/or a PNG; returns notes about anything that failed.</summary>
        public static List<string> Write(ISldWorks app, OverlayResult overlay, IList<Body2> keyBodies,
            string? partPath, string? imagePath)
        {
            var notes = new List<string>();
            var template = app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart);
            var doc = app.NewDocument(template, 0, 0, 0) as ModelDoc2;
            if (doc == null)
            {
                notes.Add("overlay: could not create a new part");
                return notes;
            }
            var part = (PartDoc)doc;
            try
            {
                AddBodies(part, overlay.Common, "COMMON", Color(Grey, 0.75), false);
                AddBodies(part, overlay.Missing, "MISSING - key only", Color(KeyGreen, 0), false);
                AddBodies(part, overlay.Extra, "EXTRA - submission only", Color(PartOrange, 0), false);

                if (!string.IsNullOrEmpty(imagePath))
                {
                    // Screenshot before the reference bodies exist, so they can never cover the result.
                    var bmp = Path.ChangeExtension(imagePath, ".bmp");
                    var activateError = 0;
                    app.ActivateDoc3(doc.GetTitle(), false, 0, ref activateError);
                    doc.ShowNamedView2("*Isometric", 7);
                    doc.ViewZoomtofit2();
                    doc.GraphicsRedraw2();
                    if (File.Exists(bmp)) File.Delete(bmp);
                    // The image must have the view's own shape: SaveBMP at any other shape keeps
                    // one side and cuts the other (a fixed 800x600 pushed the model right of
                    // centre; 0x0 clipped it). Zoom-to-fit then frames the whole model, and the
                    // crop below trims the empty background. The return value is unreliable: the file decides.
                    // Rendered large (short side 900 px, long side at most 4000) so the model stays
                    // sharp even in a small or narrow window, e.g. when document windows are tiled.
                    var (viewW, viewH) = ViewSize(doc);
                    var scale = Math.Min(900.0 / Math.Min(viewW, viewH), 4000.0 / Math.Max(viewW, viewH));
                    var shotW = (int)Math.Round(viewW * scale);
                    var shotH = (int)Math.Round(viewH * scale);
                    Log.Info(string.Format("Overlay view {0}x{1}, image {2}x{3}", viewW, viewH, shotW, shotH));
                    doc.SaveBMP(bmp, shotW, shotH);
                    if (File.Exists(bmp))
                    {
                        using (var image = new Bitmap(bmp))
                        using (var framed = Frame(image, MaxImageWidth, MaxImageHeight))
                            framed.Save(imagePath, ImageFormat.Png);
                        File.Delete(bmp);
                    }
                    else
                    {
                        notes.Add("overlay screenshot failed");
                    }
                }

                AddBodies(part, keyBodies, "KEY reference", Color(KeyGreen, 0), true);
                AddBodies(part, overlay.AlignedPart, "SUBMISSION aligned", Color(PartOrange, 0), true);

                if (!string.IsNullOrEmpty(partPath))
                {
                    if (File.Exists(partPath)) File.Delete(partPath);
                    int errors = 0, warnings = 0;
                    // As a copy: a plain SaveAs puts the file on SolidWorks' Recent Documents list,
                    // and this part holds the key's bodies (DESIGN.md 8).
                    doc.Extension.SaveAs(partPath, 0, (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy), null, ref errors, ref warnings);
                    if (!File.Exists(partPath)) notes.Add("overlay part not saved (error " + errors + ")");
                }
            }
            catch (Exception ex)
            {
                notes.Add("overlay part: " + ex.Message);
            }
            finally
            {
                app.CloseDoc(doc.GetTitle());
            }
            return notes;
        }

        private static void AddBodies(PartDoc part, IList<Body2> bodies, string label, double[] color, bool hide)
        {
            for (var n = 0; n < bodies.Count; n++)
            {
                // Copies: the source lists are reused.
                var feature = (bodies[n].Copy() is Body2 c1 ? part.CreateFeatureFromBody3(c1, false, 1) : null) as Feature
                           ?? (bodies[n].Copy() is Body2 c2 ? part.CreateFeatureFromBody3(c2, false, 0) : null) as Feature;
                if (feature == null) continue;
                var name = bodies.Count > 1 ? label + " " + (n + 1) : label;
                try
                {
                    feature.Name = name;
                    feature.SetMaterialPropertyValues2(color, (int)swInConfigurationOpts_e.swAllConfiguration, null);
                    if (feature.GetFaces() is object[] faces && faces.Length > 0 && faces[0] is Face2 face && face.GetBody() is Body2 body)
                    {
                        body.Name = name;
                        body.MaterialPropertyValues2 = color;
                        if (hide) body.HideBody(true);
                    }
                }
                catch (Exception)
                {
                    // cosmetic only
                }
            }
        }

        private const int MaxImageWidth = 1000;
        private const int MaxImageHeight = 750;

        /// <summary>The graphics area's size in pixels, from the active view's visible box; 4:3 if unknown.</summary>
        internal static (int Width, int Height) ViewSize(ModelDoc2 doc)
        {
            try
            {
                if (doc.ActiveView is ModelView view && view.GetVisibleBox() is Array box && box.Length >= 4)
                {
                    int At(int i) => Convert.ToInt32(box.GetValue(i));
                    int w = Math.Abs(At(2) - At(0)), h = Math.Abs(At(3) - At(1));
                    if (w >= 100 && h >= 100) return (w, h);
                }
            }
            catch (Exception)
            {
                // fall through to the default shape
            }
            return (800, 600);
        }

        /// <summary>Crops to the model plus a margin, then scales down to fit <paramref name="maxWidth"/> x <paramref name="maxHeight"/>.</summary>
        internal static Bitmap Frame(Bitmap image, int maxWidth, int maxHeight)
        {
            var content = ContentBounds(image);
            var margin = (int)(Math.Max(content.Width, content.Height) * 0.08) + 12;
            var crop = Rectangle.Intersect(new Rectangle(0, 0, image.Width, image.Height),
                Rectangle.Inflate(content, margin, margin));
            var scale = Math.Min(1.0, Math.Min((double)maxWidth / crop.Width, (double)maxHeight / crop.Height));
            var result = new Bitmap(Math.Max(1, (int)Math.Round(crop.Width * scale)), Math.Max(1, (int)Math.Round(crop.Height * scale)));
            using (var g = Graphics.FromImage(result))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(image, new Rectangle(0, 0, result.Width, result.Height), crop, GraphicsUnit.Pixel);
            }
            return result;
        }

        /// <summary>
        /// The model's extent in a SolidWorks screenshot: its dark edge lines and the
        /// coloured (green/orange) bodies. The default backgrounds are light and grey, so
        /// they are skipped. On a dark or coloured background everything counts, and
        /// the whole image is kept.
        /// </summary>
        internal static Rectangle ContentBounds(Bitmap image)
        {
            var all = new Rectangle(0, 0, image.Width, image.Height);
            var data = image.LockBits(all, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var bytes = new byte[data.Stride * image.Height];
                Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
                int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
                for (var y = 0; y < image.Height; y++)
                {
                    var row = y * data.Stride;
                    for (var x = 0; x < image.Width; x++)
                    {
                        int b = bytes[row + x * 4], g = bytes[row + x * 4 + 1], r = bytes[row + x * 4 + 2];
                        var dark = r * 299 + g * 587 + b * 114 < 150 * 1000;
                        var coloured = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) > 40;
                        if (!dark && !coloured) continue;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
                return maxX < 0 ? all : Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
            }
            finally
            {
                image.UnlockBits(data);
            }
        }

        // Material property values: RGB, ambient, diffuse, specular, shininess, transparency, emission.
        private static double[] Color(double[] rgb, double transparency) =>
            new[] { rgb[0], rgb[1], rgb[2], 1.0, 1.0, 0.3, 0.3, transparency, 0.0 };
    }
}
