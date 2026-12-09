// SPDX-License-Identifier: Apache-2.0
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Kosha.CadCore;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Kosha.SolidWorks
{
    /// <summary>SolidWorks answers for the shared CAD core. Called on SolidWorks' main thread only.</summary>
    public sealed class SolidWorksHost : ICadHost, ICadHostWorkspace, ICadHostPdf, ICadHostConfigurations
    {
        readonly ISldWorks app;

        public SolidWorksHost(ISldWorks app) { this.app = app; }

        public string ProgramName => "SOLIDWORKS " + SafeRevision();
        public CadTheme Theme => CadTheme.Light;

        string SafeRevision()
        {
            try { return app.RevisionNumber(); } catch (Exception) { return ""; }
        }

        static CadDocumentKind KindOf(ModelDoc2 doc)
        {
            switch (doc.GetType())
            {
                case (int)swDocumentTypes_e.swDocPART: return CadDocumentKind.Part;
                case (int)swDocumentTypes_e.swDocASSEMBLY: return CadDocumentKind.Assembly;
                case (int)swDocumentTypes_e.swDocDRAWING: return CadDocumentKind.Drawing;
                default: return CadDocumentKind.Other;
            }
        }

        static CadDocument Wrap(ModelDoc2 doc) => doc == null ? null : new CadDocument(doc.GetPathName(), doc.GetTitle(), KindOf(doc), doc);
        static ModelDoc2 M(CadDocument d) => (ModelDoc2)d.Native;

        public CadDocument ActiveDocument => Wrap(app.ActiveDoc as ModelDoc2);

        public string ActiveConfiguration(CadDocument doc)
        {
            try { return M(doc).ConfigurationManager.ActiveConfiguration?.Name ?? ""; }
            catch (Exception) { return ""; }
        }

        /// <summary>Custom properties: configuration-specific values override file-level ones.</summary>
        public IDictionary<string, string> ReadProperties(CadDocument doc) => Properties(M(doc), ActiveConfiguration(doc));

        static readonly HashSet<string> PartNumberAliases = new HashSet<string>(
            PartNumbers.PartNumberKeys, StringComparer.OrdinalIgnoreCase);

        static Dictionary<string, string> Properties(ModelDoc2 doc, string config)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cfg in new[] { "", config })
            {
                if (cfg == null) continue;
                CustomPropertyManager mgr;
                try { mgr = doc.Extension.get_CustomPropertyManager(cfg); }
                catch (Exception) { continue; }
                if (!(mgr?.GetNames() is object[] names)) continue;
                var cfgProps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var n in names)
                {
                    string name = Convert.ToString(n);
                    mgr.Get6(name, false, out string val, out string resolved, out bool _, out bool _);
                    string v = ResolveSwToken(doc, string.IsNullOrEmpty(resolved) ? val : resolved);
                    if (!string.IsNullOrEmpty(v)) cfgProps[name] = v;
                }
                if (cfg.Length > 0 && cfgProps.Keys.Any(k => PartNumberAliases.Contains(k)))
                {
                    foreach (var alias in PartNumberAliases)
                        if (!cfgProps.ContainsKey(alias)) result.Remove(alias);
                }
                foreach (var kv in cfgProps) result[kv.Key] = kv.Value;
            }
            return result;
        }

        /// <summary>Every configuration of a multi-configuration part, with its own properties, material and mass.</summary>
        public IList<CadConfigurationInfo> ReadConfigurations(CadDocument doc)
        {
            var rows = new List<CadConfigurationInfo>();
            var model = M(doc);
            if (model == null) return rows;
            try
            {
                if (!(model.GetConfigurationNames() is object[] names) || names.Length <= 1) return rows;
                foreach (var o in names)
                {
                    string name = Convert.ToString(o) ?? "";
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var props = Properties(model, name);
                    props.TryGetValue("Mass", out string mass);
                    rows.Add(new CadConfigurationInfo
                    {
                        Name = name,
                        Properties = props,
                        Material = Material(model, name),
                        MassKg = ParseNumber(mass),
                    });
                }
            }
            catch (Exception) { }
            return rows;
        }

        /// <summary>The bodies SolidWorks folded into a weldment part's cut list, one row each.</summary>
        public IList<CadCutListItem> ReadCutList(CadDocument doc)
        {
            var rows = new List<CadCutListItem>();
            var model = M(doc);
            if (model == null || doc.Kind != CadDocumentKind.Part) return rows;
            try
            {
                for (Feature feat = model.FirstFeature() as Feature; feat != null; feat = feat.GetNextFeature() as Feature)
                {
                    string type = "";
                    try { type = feat.GetTypeName2(); } catch (Exception) { }
                    if (!string.Equals(type, "CutListFolder", StringComparison.OrdinalIgnoreCase)) continue;
                    bool suppressed = false;
                    try { suppressed = feat.IsSuppressed(); } catch (Exception) { }
                    if (suppressed) continue;
                    var entry = CutListEntry(feat, rows.Count + 1);
                    if (entry != null) rows.Add(entry);
                }
            }
            catch (Exception) { }
            return rows;
        }

        static CadCutListItem CutListEntry(Feature feat, int fallbackItemNo)
        {
            var props = FeatureProperties(feat);
            string description = Prop(props, "DESCRIPTION", "Description");
            string partNumber = Prop(props, "Number", "PartNo", "Part Number", "PartNumber");
            string material = Prop(props, "MATERIAL", "Material");
            string profile = Prop(props, "PROFILE", "Profile");
            string length = Prop(props, "LENGTH", "Length");
            string mass = Prop(props, "MASS", "Mass");
            string quantity = Prop(props, "QUANTITY", "Quantity", "QTY");
            if (description.Length == 0 && partNumber.Length == 0 && profile.Length == 0 && length.Length == 0)
                return null;
            int itemNo = fallbackItemNo;
            if (int.TryParse(Prop(props, "ITEM NUMBER", "Item Number", "ITEM NO", "ItemNo"), out int number) && number > 0)
                itemNo = number;
            int qty = 1;
            if (int.TryParse(quantity, out int q) && q > 0) qty = q;
            return new CadCutListItem
            {
                ItemNo = itemNo,
                PartNumber = partNumber,
                Description = description,
                Material = material,
                LengthMm = ParseNumber(length),
                Quantity = qty,
                MassKg = ParseNumber(mass),
                Profile = profile,
            };
        }

        static Dictionary<string, string> FeatureProperties(Feature feat)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var mgr = feat.CustomPropertyManager;
                if (!(mgr?.GetNames() is object[] names)) return result;
                foreach (var n in names)
                {
                    string name = Convert.ToString(n) ?? "";
                    if (name.Length == 0) continue;
                    mgr.Get6(name, false, out string val, out string resolved, out bool _, out bool _);
                    string value = string.IsNullOrEmpty(resolved) ? val : resolved;
                    if (!string.IsNullOrWhiteSpace(value)) result[name] = value.Trim();
                }
            }
            catch (Exception) { }
            return result;
        }

        static string Prop(IDictionary<string, string> props, params string[] names)
        {
            foreach (var name in names)
                if (props.TryGetValue(name, out string value) && !string.IsNullOrWhiteSpace(value)) return value.Trim();
            return "";
        }

        static readonly Regex NumberPattern = new Regex(@"[-+]?\d+(?:[.,]\d+)?", RegexOptions.CultureInvariant);

        static double? ParseNumber(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var match = NumberPattern.Match(text);
            if (!match.Success) return null;
            string number = match.Value;
            number = number.Contains(",") && number.Contains(".") ? number.Replace(",", "") : number.Replace(',', '.');
            return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : null;
        }

        static string ResolveSwToken(ModelDoc2 doc, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            string trimmed = value.Trim();
            string clean = trimmed.Trim('"');
            if (clean.StartsWith("$PRP:", StringComparison.OrdinalIgnoreCase) ||
                clean.StartsWith("$PRPSHEET:", StringComparison.OrdinalIgnoreCase))
            {
                int idx = clean.IndexOf(':');
                clean = clean.Substring(idx + 1).Trim().Trim('"');
            }
            if (clean.Equals("SW-File Name", StringComparison.OrdinalIgnoreCase))
            {
                string path = doc?.GetPathName() ?? "";
                return string.IsNullOrEmpty(path) ? (doc?.GetTitle() ?? "") : Path.GetFileNameWithoutExtension(path);
            }
            if (clean.Equals("SW-Author", StringComparison.OrdinalIgnoreCase))
            {
                try { return (doc?.SummaryInfo[(int)swSummInfoField_e.swSumInfoAuthor] ?? "").Trim(); }
                catch (Exception) { return ""; }
            }
            if (clean.Equals("SW-Title", StringComparison.OrdinalIgnoreCase))
            {
                try { return (doc?.SummaryInfo[(int)swSummInfoField_e.swSumInfoTitle] ?? "").Trim(); }
                catch (Exception) { return ""; }
            }
            if (clean.StartsWith("SW-", StringComparison.OrdinalIgnoreCase) && trimmed.StartsWith("\"") && trimmed.EndsWith("\""))
                return "";
            return trimmed;
        }

        public void WriteProperty(CadDocument doc, string name, string value)
        {
            if (doc == null || string.IsNullOrEmpty(name)) return;
            try
            {
                var mgr = M(doc).Extension.get_CustomPropertyManager("");
                if (mgr == null) return;
                // An empty value is allowed: it clears the property. Never let a COM failure reach SolidWorks.
                mgr.Add3(name, (int)swCustomInfoType_e.swCustomInfoText, value ?? "",
                         (int)swCustomPropertyAddOption_e.swCustomPropertyReplaceValue);
            }
            catch (Exception) { }
        }

        public string ReadMaterial(CadDocument doc) => Material(M(doc), ActiveConfiguration(doc));

        static string Material(ModelDoc2 doc, string config)
        {
            if (!(doc is PartDoc part)) return "";
            try { return part.GetMaterialPropertyName2(config, out string _) ?? ""; }
            catch (Exception) { return ""; }
        }

        public CadPhysical ReadPhysical(CadDocument doc)
        {
            try
            {
                var m = M(doc);
                var mp = m.Extension.CreateMassProperty();
                if (mp == null) return null;
                double[] b = m is PartDoc part ? part.GetPartBox(true) as double[] : m is AssemblyDoc asm ? asm.GetBox(0) as double[] : null;
                var box = b != null && b.Length >= 6
                    ? new[] { Math.Abs(b[3] - b[0]) * 1000, Math.Abs(b[4] - b[1]) * 1000, Math.Abs(b[5] - b[2]) * 1000 }.OrderByDescending(x => x).ToArray()
                    : new double[3];
                return new CadPhysical { MassKg = mp.Mass, VolumeMm3 = mp.Volume * 1e9, AreaMm2 = mp.SurfaceArea * 1e6, BoxMm = box };
            }
            catch (Exception) { return null; }
        }

        /// <summary>Direct children merged by file and configuration. Suppressed, envelope and excluded-from-BOM parts are skipped.</summary>
        public IList<CadComponent> ReadStructure(CadDocument doc)
        {
            var rows = new Dictionary<string, CadComponent>(StringComparer.OrdinalIgnoreCase);
            if (!(M(doc) is AssemblyDoc asm)) return new List<CadComponent>();
            try { asm.ResolveAllLightWeightComponents(false); } catch (Exception) { }
            if (!(asm.GetComponents(true) is object[] comps)) return new List<CadComponent>();
            foreach (var o in comps)
            {
                if (!(o is Component2 c) || c.IsSuppressed() || c.IsEnvelope() || c.ExcludeFromBOM) continue;
                string path = c.GetPathName();
                string cfg = c.ReferencedConfiguration ?? "";
                string key = path + "|" + cfg;
                if (rows.TryGetValue(key, out var row)) { row.Quantity++; continue; }
                var model = c.GetModelDoc2() as ModelDoc2;
                rows[key] = new CadComponent
                {
                    Path = path, Configuration = cfg, Quantity = 1, IsVirtual = c.IsVirtual,
                    Properties = model != null ? Properties(model, cfg) : new Dictionary<string, string>(),
                    Material = model != null ? Material(model, cfg) : "",
                };
            }
            return rows.Values.ToList();
        }

        public IList<CadDocument> ReferencedDocumentsDeepestFirst(CadDocument doc)
        {
            var depth = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var docs = new Dictionary<string, ModelDoc2>(StringComparer.OrdinalIgnoreCase);
            if (M(doc) is AssemblyDoc asm) Walk(asm, 1, depth, docs, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            return depth.OrderByDescending(kv => kv.Value).Select(kv => Wrap(docs[kv.Key])).ToList();
        }

        static void Walk(AssemblyDoc asm, int level, Dictionary<string, int> depth, Dictionary<string, ModelDoc2> docs, HashSet<string> stack)
        {
            if (!(asm.GetComponents(true) is object[] comps)) return;
            foreach (var o in comps)
            {
                if (!(o is Component2 c) || c.IsSuppressed() || c.IsVirtual) continue;
                string path = c.GetPathName();
                if (!(c.GetModelDoc2() is ModelDoc2 model) || string.IsNullOrEmpty(path)) continue;
                if (!depth.TryGetValue(path, out int d) || d < level) depth[path] = level;
                docs[path] = model;
                if (model is AssemblyDoc sub && stack.Add(path))
                {
                    Walk(sub, level + 1, depth, docs, stack);
                    stack.Remove(path);
                }
            }
        }

        public bool HasUnsavedChanges(CadDocument doc) => M(doc).GetSaveFlag();

        public bool Save(CadDocument doc)
        {
            int e = 0, w = 0;
            return M(doc).Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref e, ref w);
        }

        /// <summary>Saves the open document under another path (Save As, not a copy: the document stays open there).</summary>
        public bool SaveAs(CadDocument doc, string targetPath)
        {
            if (doc == null || string.IsNullOrEmpty(targetPath)) return false;
            try
            {
                string dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                int errors = 0, warnings = 0;
                return M(doc).Extension.SaveAs(targetPath, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, ref errors, ref warnings);
            }
            catch (Exception) { return false; }
        }

        public byte[] ExportPreviewPng(CadDocument doc) => ExportCopy(doc, ".png");

        public byte[] ExportDrawingPdf(CadDocument doc) =>
            doc != null && doc.Kind == CadDocumentKind.Drawing ? ExportCopy(doc, ".pdf") : null;

        public byte[] ExportMeshStl(CadDocument doc)
        {
            app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swSTLBinaryFormat, true);
            app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swSTLComponentsIntoOneFile, true);
            app.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swSTLQuality, (int)swSTLQuality_e.swSTLQuality_Coarse);
            app.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swExportStlUnits, (int)swLengthUnit_e.swMM);
            return ExportCopy(doc, ".stl");
        }

        static byte[] ExportCopy(CadDocument doc, string extension)
        {
            string tmp = Path.Combine(Path.GetTempPath(), "Kosha_" + Guid.NewGuid().ToString("N") + extension);
            try
            {
                int errors = 0, warnings = 0;
                bool ok = M(doc).Extension.SaveAs(tmp, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy), null, ref errors, ref warnings);
                return ok && File.Exists(tmp) ? File.ReadAllBytes(tmp) : null;
            }
            catch (Exception) { return null; }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { }
            }
        }

        public byte[] ReadFileBytes(CadDocument doc)
        {
            try
            {
                using (var fs = new FileStream(doc.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var ms = new MemoryStream())
                {
                    fs.CopyTo(ms);
                    return ms.ToArray();
                }
            }
            catch (IOException)
            {
                return ExportCopy(doc, Path.GetExtension(doc.Path));   // locked: save a copy and read that instead
            }
        }

        public void Close(CadDocument doc) => app.CloseDoc(M(doc).GetTitle());

        public CadDocument Open(string path, CadDocumentKind kind)
        {
            int type = kind == CadDocumentKind.Assembly ? (int)swDocumentTypes_e.swDocASSEMBLY
                     : kind == CadDocumentKind.Drawing ? (int)swDocumentTypes_e.swDocDRAWING : (int)swDocumentTypes_e.swDocPART;
            int errs = 0, warns = 0;
            return Wrap(app.OpenDoc6(path, type, (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref errs, ref warns));
        }

        /// <summary>Inserts a part or assembly file into the active assembly, opening it silently first when needed.</summary>
        public bool InsertComponent(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            try
            {
                if (!(app.ActiveDoc is ModelDoc2 active) || !(active is AssemblyDoc asm)) return false;
                string activeTitle = active.GetTitle();
                int docType = Path.GetExtension(path).Equals(".sldasm", StringComparison.OrdinalIgnoreCase)
                    ? (int)swDocumentTypes_e.swDocASSEMBLY
                    : (int)swDocumentTypes_e.swDocPART;
                if (app.GetOpenDocumentByName(path) == null)
                {
                    int openErrors = 0, openWarnings = 0;
                    app.OpenDoc6(path, docType, (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref openErrors, ref openWarnings);
                    if (!string.IsNullOrEmpty(activeTitle))
                    {
                        int activateErrors = 0;
                        app.ActivateDoc3(activeTitle, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activateErrors);
                    }
                }
                var comp = asm.AddComponent5(path, (int)swAddComponentConfigOptions_e.swAddComponentConfigOptions_CurrentSelectedConfig,
                    "", false, "", 0.0, 0.0, 0.0);
                return comp != null;
            }
            catch (Exception) { return false; }
        }
    }
}
