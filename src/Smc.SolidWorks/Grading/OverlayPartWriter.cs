using System;
using System.Collections.Generic;
using System.Drawing.Imaging;
using System.IO;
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
                    doc.SaveBMP(bmp, 800, 600); // return value is unreliable: the file decides
                    if (File.Exists(bmp))
                    {
                        using (var image = System.Drawing.Image.FromFile(bmp)) image.Save(imagePath, ImageFormat.Png);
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
                    doc.Extension.SaveAs(partPath, 0, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, ref errors, ref warnings);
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

        // Material property values: RGB, ambient, diffuse, specular, shininess, transparency, emission.
        private static double[] Color(double[] rgb, double transparency) =>
            new[] { rgb[0], rgb[1], rgb[2], 1.0, 1.0, 0.3, 0.3, transparency, 0.0 };
    }
}
