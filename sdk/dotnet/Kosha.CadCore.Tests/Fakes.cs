// SPDX-License-Identifier: Apache-2.0
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Kosha.Client;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Kosha.CadCore.Tests
{
    /// <summary>A CAD program in memory: documents are real files in a temporary workspace.</summary>
    public sealed class FakeCadHost : ICadHost, ICadHostWorkspace, ICadHostPdf, ICadHostReferences
    {
        public sealed class CopyCall
        {
            public string SourcePath;
            public string TargetPath;
            public Dictionary<string, string> ChildReferenceMap;
        }

        public sealed class ReplaceCall
        {
            public string ParentPath;
            public string OldChildPath;
            public string NewChildPath;
        }

        public readonly Dictionary<string, Dictionary<string, string>> Props = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, List<CadDocument>> References = new Dictionary<string, List<CadDocument>>(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Unsaved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Log = new List<string>();
        public readonly List<CopyCall> CopyCalls = new List<CopyCall>();
        public readonly List<ReplaceCall> ReplaceCalls = new List<ReplaceCall>();
        public CadDocument Active { get; set; }

        public string ProgramName => "FakeCAD 1.0";
        public CadTheme Theme => CadTheme.Light;
        public CadDocument ActiveDocument => Active;

        public CadDocument Add(string path, CadDocumentKind kind, string content = "content", Dictionary<string, string> props = null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content);
            Props[path] = props ?? new Dictionary<string, string>();
            return new CadDocument(path, Path.GetFileName(path), kind, null);
        }

        public IDictionary<string, string> ReadProperties(CadDocument doc) =>
            Props.TryGetValue(doc.Path, out var p) ? new Dictionary<string, string>(p) : new Dictionary<string, string>();

        public void WriteProperty(CadDocument doc, string name, string value)
        {
            if (!Props.TryGetValue(doc.Path, out var props)) Props[doc.Path] = props = new Dictionary<string, string>();
            props[name] = value;
            Unsaved.Add(doc.Path);
        }

        public string ActiveConfiguration(CadDocument doc) => "Default";
        public string ReadMaterial(CadDocument doc) =>
            Props.TryGetValue(doc.Path, out var p) && p.TryGetValue("Material", out var m) ? m : "";
        public CadPhysical ReadPhysical(CadDocument doc) =>
            new CadPhysical { MassKg = 1.5, VolumeMm3 = 190000, AreaMm2 = 22000, BoxMm = new double[] { 220, 120, 80 } };

        public IList<CadComponent> ReadStructure(CadDocument doc) =>
            (References.TryGetValue(doc.Path, out var refs) ? refs : new List<CadDocument>())
            .Select(r => new CadComponent
            {
                Path = r.Path,
                Properties = Props.TryGetValue(r.Path, out var props) ? props : new Dictionary<string, string>(),
                Quantity = 2,
            }).ToList();

        public IList<CadDocument> ReferencedDocumentsDeepestFirst(CadDocument doc) =>
            References.TryGetValue(doc.Path, out var refs) ? refs : new List<CadDocument>();

        public bool HasUnsavedChanges(CadDocument doc) => Unsaved.Contains(doc.Path);

        public bool Save(CadDocument doc)
        {
            Log.Add("save " + doc.FileName);
            Unsaved.Remove(doc.Path);
            return true;
        }

        public byte[] ExportPreviewPng(CadDocument doc) => new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        public byte[] ExportMeshStl(CadDocument doc) => Encoding.ASCII.GetBytes("solid x\nendsolid x\n");
        public byte[] ExportDrawingPdf(CadDocument doc) =>
            doc != null && doc.Kind == CadDocumentKind.Drawing ? Encoding.ASCII.GetBytes("%PDF-1.4\n%fake\n") : null;
        public byte[] ReadFileBytes(CadDocument doc) => File.ReadAllBytes(doc.Path);

        public void Close(CadDocument doc) => Log.Add("close " + doc.FileName);

        public CadDocument Open(string path, CadDocumentKind kind)
        {
            Log.Add("open " + Path.GetFileName(path));
            Active = new CadDocument(path, Path.GetFileName(path), kind, null);
            return Active;
        }

        /// <summary>Saves a copy under another path; properties and references follow the document.</summary>
        public bool SaveAs(CadDocument doc, string targetPath)
        {
            Log.Add("saveas " + Path.GetFileName(targetPath));
            string dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.Copy(doc.Path, targetPath, true);
            if (Props.TryGetValue(doc.Path, out var props)) Props[targetPath] = new Dictionary<string, string>(props);
            if (References.TryGetValue(doc.Path, out var refs)) References[targetPath] = new List<CadDocument>(refs);
            Unsaved.Remove(doc.Path);
            return true;
        }

        public bool InsertComponent(string path)
        {
            Log.Add("insert " + Path.GetFileName(path));
            return true;
        }

        /// <summary>Copies the file and its properties; references follow the copy with the given remapping.</summary>
        public bool CopyDocument(string sourcePath, string targetPath, IDictionary<string, string> childReferenceMap)
        {
            var map = childReferenceMap == null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(childReferenceMap, StringComparer.OrdinalIgnoreCase);
            CopyCalls.Add(new CopyCall { SourcePath = sourcePath, TargetPath = targetPath, ChildReferenceMap = map });
            Log.Add("copy " + Path.GetFileName(targetPath));
            if (string.IsNullOrEmpty(sourcePath) || string.IsNullOrEmpty(targetPath) || !File.Exists(sourcePath)) return false;
            string dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.Copy(sourcePath, targetPath, true);
            if (Props.TryGetValue(sourcePath, out var props))
                Props[targetPath] = new Dictionary<string, string>(props);
            if (References.TryGetValue(sourcePath, out var refs))
            {
                var copied = new List<CadDocument>();
                foreach (var r in refs)
                {
                    string path = map.TryGetValue(r.Path, out var replacement) ? replacement : r.Path;
                    copied.Add(new CadDocument(path, Path.GetFileName(path), r.Kind, null));
                }
                References[targetPath] = copied;
            }
            return true;
        }

        /// <summary>Repoints the parent's in-memory reference, so a later structure read shows the new child.</summary>
        public bool ReplaceReference(string parentPath, string oldChildPath, string newChildPath)
        {
            ReplaceCalls.Add(new ReplaceCall { ParentPath = parentPath, OldChildPath = oldChildPath, NewChildPath = newChildPath });
            Log.Add("replace " + Path.GetFileName(oldChildPath) + " -> " + Path.GetFileName(newChildPath) +
                    " in " + Path.GetFileName(parentPath));
            if (References.TryGetValue(parentPath, out var refs))
            {
                for (int i = 0; i < refs.Count; i++)
                {
                    if (!string.Equals(refs[i].Path, oldChildPath, StringComparison.OrdinalIgnoreCase)) continue;
                    refs[i] = new CadDocument(newChildPath, Path.GetFileName(newChildPath), refs[i].Kind, null);
                }
            }
            return true;
        }
    }

    public sealed class YesPrompts : IUserPrompts
    {
        public readonly List<string> Asked = new List<string>();
        public bool Answer { get; set; } = true;
        public bool Confirm(string title, string message) { Asked.Add(title); return Answer; }
    }

    /// <summary>The add-in endpoints of the Kosha server, in memory, following the server's real replies.</summary>
    public sealed class FakeKoshaServer : HttpMessageHandler
    {
        public sealed class Doc
        {
            public int Id; public string Folder; public string FileName; public string PartNumber = ""; public string Revision = "A"; public int Version = 1;
            public int? CheckedOutBy; public byte[] Content; public string State = "in_work"; public JObject Props; public JToken Structure;
            public byte[] DrawingPdf;
            public string Source;
        }

        public readonly List<Doc> Docs = new List<Doc>();
        public readonly List<string> Calls = new List<string>();
        /// <summary>Values the server asks the add-in to write back into every file, like the real property map.</summary>
        public readonly Dictionary<string, string> ServerWriteback = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> NumberPrefixes = new List<string>();
        /// <summary>What the relocate endpoint reports as the parent assemblies of the moved part.</summary>
        public readonly List<object> RelocateWhereUsed = new List<object>();
        public int UserId = 7;
        public bool Offline;
        int nextNumber = 1;

        /// <summary>Folder path ("Kosha/Products/Mixers", any case) → id; the root "Kosha" is 1, like on a fresh server.</summary>
        readonly Dictionary<string, int> folderIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["Kosha"] = 1 };

        public Doc Find(string folder, string name) =>
            Docs.FirstOrDefault(d => string.Equals(d.Folder, folder, StringComparison.OrdinalIgnoreCase) &&
                                     string.Equals(d.FileName, name, StringComparison.OrdinalIgnoreCase));

        static string Sha(byte[] b) => KoshaApiClient.Sha256(b);

        /// <summary>Id of a folder path, creating it (and its parents) like the server's check-in does.</summary>
        public int FolderId(string path)
        {
            var parts = (path ?? "").Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            if (parts.Count == 0 || !string.Equals(parts[0], "Kosha", StringComparison.OrdinalIgnoreCase)) parts.Insert(0, "Kosha");
            int id = 1;
            for (int i = 1; i <= parts.Count; i++)
            {
                string key = string.Join("/", parts.Take(i));
                if (!folderIds.TryGetValue(key, out id)) folderIds[key] = id = folderIds.Count + 1;
            }
            return id;
        }

        JObject Folders()
        {
            var list = folderIds.Select(kv =>
            {
                int cut = kv.Key.LastIndexOf('/');
                return new { id = kv.Value, parent_id = cut < 0 ? (int?)null : folderIds[kv.Key.Substring(0, cut)], name = kv.Key.Substring(cut + 1) };
            });
            return JObject.FromObject(new { folders = list.ToList() });
        }

        JObject Summary(Doc d) => JObject.FromObject(new
        {
            exists = true, id = d.Id, folder_id = FolderId(d.Folder), filename = d.FileName, part_number = d.PartNumber,
            revision = d.Revision, version = d.Version, state = d.State,
            state_label = d.State == "released" ? "Released" : "In work", checked_out_by = d.CheckedOutBy,
            checked_out_name = d.CheckedOutBy == null ? null : d.CheckedOutBy == UserId ? "Asha Menon" : "Daniel Okafor",
            latest_sha = Sha(d.Content),
            actions = new Dictionary<string, object>
            {
                ["checkout"] = d.CheckedOutBy == null ? (object)new { ok = true } : new { ok = false, why = "Checked out by someone else." },
            },
            writeback = ServerWriteback.Count == 0 ? null : ServerWriteback,
        });

        static HttpResponseMessage Json(object o, HttpStatusCode code = HttpStatusCode.OK) =>
            new HttpResponseMessage(code) { Content = new StringContent(JsonConvert.SerializeObject(o), Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (Offline) throw new HttpRequestException("No route to host");
            string path = req.RequestUri.AbsolutePath;
            Calls.Add(req.Method + " " + path);
            if (path == "/api/auth/login")
            {
                var b = JObject.Parse(await req.Content.ReadAsStringAsync());
                if ((string)b["password"] != "right") return Json(new { error = "Wrong user name or password.", code = "bad_login" }, HttpStatusCode.BadRequest);
                return Json(new { token = "tok-123", user = new { id = UserId, username = (string)b["username"], full_name = "Asha Menon", role = "engineer" } });
            }
            if (req.Headers.Authorization?.Parameter != "tok-123") return Json(new { error = "Please sign in.", code = "unauthorized" }, HttpStatusCode.Unauthorized);
            var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query);
            switch (path)
            {
                case "/api/auth/me":
                    return Json(new { user = new { id = UserId, username = "asha", full_name = "Asha Menon", role = "engineer" } });
                case "/api/addin/status":
                    var d = Find(q["folder"], q["filename"]);
                    return d == null ? Json(new { exists = false }) : Json(Summary(d));
                case "/api/addin/checkout":
                {
                    var b = JObject.Parse(await req.Content.ReadAsStringAsync());
                    var doc = Find((string)b["folder"], (string)b["filename"]);
                    if (doc == null) return Json(new { error = "This file is not in Kosha yet.", code = "not_found" }, HttpStatusCode.NotFound);
                    if (doc.CheckedOutBy != null) return Json(new { error = "Already checked out.", code = "conflict" }, HttpStatusCode.Conflict);
                    doc.CheckedOutBy = UserId;
                    return Json(Summary(doc));
                }
                case "/api/addin/relocate":
                {
                    var b = JObject.Parse(await req.Content.ReadAsStringAsync());
                    var doc = Docs.FirstOrDefault(x => x.Id == (int)b["document_id"]);
                    if (doc == null) return Json(new { error = "File not found", code = "not_found" }, HttpStatusCode.NotFound);
                    if (doc.CheckedOutBy != null && doc.CheckedOutBy != UserId)
                        return Json(new { error = "Checked out by someone else.", code = "checked_out_by_other" }, HttpStatusCode.Conflict);
                    if (doc.State != "in_work")
                        return Json(new { error = "Not in work.", code = "not_in_work" }, HttpStatusCode.Conflict);
                    string folder = (string)b["new_folder"];
                    if (!string.IsNullOrWhiteSpace(folder))
                    {
                        folder = folder.Replace('\\', '/').Trim('/');
                        if (!folder.StartsWith("Kosha", StringComparison.OrdinalIgnoreCase)) folder = "Kosha/" + folder;
                        doc.Folder = folder;
                    }
                    string name = (string)b["new_filename"];
                    if (!string.IsNullOrWhiteSpace(name)) doc.FileName = Path.GetFileName(name);
                    string partNumber = (string)b["new_part_number"];
                    if (!string.IsNullOrWhiteSpace(partNumber)) doc.PartNumber = partNumber.Trim().ToUpperInvariant();
                    return Json(new
                    {
                        id = doc.Id, folder = doc.Folder, folder_id = FolderId(doc.Folder), filename = doc.FileName,
                        part_number = doc.PartNumber, revision = doc.Revision, state = doc.State, version = doc.Version,
                        where_used = RelocateWhereUsed,
                    });
                }
                case "/api/addin/checkin":
                {
                    var form = await ReadForm(req);
                    var folder = form["folder"].Text;
                    var name = form["file"].FileName;
                    var doc = Find(folder, name);
                    if (doc != null && doc.CheckedOutBy != UserId)
                        return Json(new { error = "Check the file out first.", code = "conflict" }, HttpStatusCode.Conflict);
                    var props = JObject.Parse(form["props"].Text);
                    // like the server: the same content without properties, preview or mesh makes no new version
                    bool unchanged = doc != null && Sha(doc.Content) == Sha(form["file"].Bytes) && props.Count == 0 &&
                                     !form.ContainsKey("preview") && !form.ContainsKey("mesh") && !form.ContainsKey("pdf");
                    if (doc == null) { doc = new Doc { Id = Docs.Count + 1, Folder = folder, FileName = name }; Docs.Add(doc); }
                    else if (!unchanged) doc.Version++;
                    doc.Content = form["file"].Bytes;
                    doc.Props = props;
                    if (props["part_number"] != null) doc.PartNumber = (string)props["part_number"];
                    doc.Source = form["source"].Text;
                    doc.Structure = form.ContainsKey("structure") ? JToken.Parse(form["structure"].Text) : null;
                    doc.DrawingPdf = form.ContainsKey("pdf") ? form["pdf"].Bytes : null;
                    doc.CheckedOutBy = form["keep_checked_out"].Text == "1" ? (int?)UserId : null;
                    var s = Summary(doc);
                    if (doc.Structure != null) s["bom"] = JObject.FromObject(new { id = 1 });
                    return Json(s);
                }
                case "/api/addin/writeback":
                {
                    var doc = Docs.FirstOrDefault(x => x.Id.ToString() == q["document_id"]);
                    if (doc == null) return Json(new { error = "File not found", code = "not_found" }, HttpStatusCode.NotFound);
                    return Json(new { properties = ServerWriteback });
                }
                case "/api/numbering/next":
                {
                    var b = JObject.Parse(await req.Content.ReadAsStringAsync());
                    NumberPrefixes.Add((string)b["prefix"] ?? "");
                    return Json(new { part_number = "MX-100-" + (nextNumber++).ToString("000") });
                }
                case "/api/folders":
                    return Json(Folders());
                case "/api/documents":
                    return Json(new { documents = Docs.Where(x => q["checked_out"] != "me" || x.CheckedOutBy == UserId).Select(Summary).ToList() });
                case "/api/addin/similar":
                    return Json(new { similar = new[] { new { id = 1, part_number = "STD-BH-2208", description = "BEARING HOUSING", score = 0.93 } } });
            }
            if (path.StartsWith("/api/documents/") && path.EndsWith("/undo-checkout"))
            {
                var doc = Docs.First(x => x.Id == int.Parse(path.Split('/')[3]));
                doc.CheckedOutBy = null;
                return Json(Summary(doc));
            }
            if (path.StartsWith("/api/documents/") && path.EndsWith("/file"))
            {
                var doc = Docs.First(x => x.Id == int.Parse(path.Split('/')[3]));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(doc.Content) };
            }
            return Json(new { error = "Not found", code = "not_found" }, HttpStatusCode.NotFound);
        }

        public sealed class Part { public string Text; public byte[] Bytes; public string FileName; }

        static async Task<Dictionary<string, Part>> ReadForm(HttpRequestMessage req)
        {
            var parts = new Dictionary<string, Part>();
            var multipart = (MultipartFormDataContent)req.Content;
            foreach (var c in multipart)
            {
                var cd = c.Headers.ContentDisposition;
                string name = cd.Name.Trim('"');
                var bytes = await c.ReadAsByteArrayAsync();
                parts[name] = new Part { Bytes = bytes, Text = Encoding.UTF8.GetString(bytes), FileName = cd.FileName?.Trim('"') };
            }
            return parts;
        }
    }
}
