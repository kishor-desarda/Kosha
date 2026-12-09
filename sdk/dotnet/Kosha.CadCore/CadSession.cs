// SPDX-License-Identifier: Apache-2.0
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Kosha.Client;

namespace Kosha.CadCore
{
    /// <summary>Questions the session needs a person to answer. The pane implements it with message boxes.</summary>
    public interface IUserPrompts
    {
        bool Confirm(string title, string message);
    }

    /// <summary>Everything the pane shows about the active document.</summary>
    public sealed class DocumentState
    {
        public CadDocument Document { get; set; }
        public string Title { get; set; } = "No document open";
        public string Folder { get; set; } = "";
        public string PartNumber { get; set; } = "";
        public string Description { get; set; } = "";
        public string Material { get; set; } = "";
        /// <summary>Every custom property of the open document, with its CAD name and casing kept.</summary>
        public Dictionary<string, string> Properties { get; set; } = new Dictionary<string, string>();
        public string Message { get; set; } = "";
        public string Warning { get; set; } = "";
        public DocStatus Status { get; set; }
        public bool IsInKosha => Status != null && Status.Exists;
        public bool CheckedOutToMe { get; set; }
        public bool CanCheckOut { get; set; }
        public bool CanCheckIn { get; set; }
        public bool CanUndo { get; set; }
        public bool CanGetLatest { get; set; }
        public bool CanOpenInBrowser { get; set; }
        public bool OffersComponents => Document != null && Document.Kind == CadDocumentKind.Assembly;
    }

    public sealed class CheckinOutcome
    {
        public DocStatus Result { get; set; }
        public List<string> AlsoCheckedIn { get; } = new List<string>();
        public List<string> Skipped { get; } = new List<string>();
        /// <summary>Property values Kosha sent back for the file (part number, revision, project ...).</summary>
        public Dictionary<string, string> Writeback { get; set; } = new Dictionary<string, string>();

        public string Summary()
        {
            string msg = string.Format(CultureInfo.InvariantCulture, "Checked in {0} as version {1} of revision {2}.",
                Result?.FileName, Result?.Version, Result?.Revision);
            if (AlsoCheckedIn.Count > 0) msg += Environment.NewLine + Environment.NewLine + "Also checked in: " + string.Join(", ", AlsoCheckedIn);
            if (Skipped.Count > 0) msg += Environment.NewLine + Environment.NewLine + "Skipped: " + string.Join(", ", Skipped);
            if (Result?.Bom != null) msg += Environment.NewLine + Environment.NewLine + "The engineering BOM was updated from the assembly.";
            return msg;
        }
    }

    /// <summary>One file of an assembly tree, as the Task Pane shows it: what it is, where it belongs and what may be done with it.</summary>
    public sealed class AssemblyNodeState
    {
        public CadDocument Document { get; set; }
        public string Path { get; set; } = "";
        public string FileName { get; set; } = "";
        public CadDocumentKind Kind { get; set; }
        public bool IsRoot { get; set; }
        public string KoshaFolder { get; set; } = "";
        public bool InWorkspace { get; set; }
        public string PartNumber { get; set; } = "";
        public string Description { get; set; } = "";
        public string Material { get; set; } = "";
        public Dictionary<string, string> Properties { get; set; } = new Dictionary<string, string>();
        public bool ExistsInKosha { get; set; }
        public int DocId { get; set; }
        public string Revision { get; set; } = "";
        public string State { get; set; } = "";
        public string StateLabel { get; set; } = "";
        public bool CheckedOutToMe { get; set; }
        public string CheckedOutByName { get; set; } = "";
        public bool CanCheckOut { get; set; }
        public bool CanCheckIn { get; set; }
        public bool CanUndo { get; set; }
        public bool CanGetLatest { get; set; }
        public bool HasUnsavedChanges { get; set; }
    }

    /// <summary>What a tree-wide action did, file by file, so the pane can explain every skipped one.</summary>
    public sealed class TreeActionOutcome
    {
        public List<string> Succeeded { get; } = new List<string>();
        public List<string> Skipped { get; } = new List<string>();
        public List<string> Errors { get; } = new List<string>();
        public bool Ok => Errors.Count == 0;

        public string Summary()
        {
            var lines = new List<string>();
            if (Succeeded.Count > 0) lines.Add("Done: " + string.Join(", ", Succeeded));
            if (Skipped.Count > 0) lines.Add("Skipped: " + string.Join(", ", Skipped));
            if (Errors.Count > 0) lines.Add("Errors: " + string.Join(", ", Errors));
            return lines.Count == 0 ? "Nothing needed doing." : string.Join(Environment.NewLine, lines);
        }
    }

    /// <summary>A per-file change the person asked for before a bulk upload.</summary>
    public sealed class BulkItemOverride
    {
        public bool Skip { get; set; }
        public string PartNumber { get; set; } = "";
        public string Description { get; set; } = "";
        public string TargetFolder { get; set; } = "";
    }

    /// <summary>How a bulk create-and-upload of a local assembly should behave.</summary>
    public sealed class BulkUploadOptions
    {
        /// <summary>Kosha folder for files not yet in the workspace, e.g. "Kosha/Projects/PRJ-26-001/MEC".</summary>
        public string TargetKoshaFolder { get; set; } = "Kosha";
        public string PartNumberPrefix { get; set; } = "";
        public bool AutoNumberMissing { get; set; } = true;
        /// <summary>Save files from outside the workspace into it before uploading them.</summary>
        public bool MoveIntoWorkspace { get; set; }
        /// <summary>When set, written as the "Project" property so Kosha links every file and item to it.</summary>
        public string ProjectCode { get; set; } = "";
        public string Comment { get; set; } = "";
        public bool KeepCheckedOut { get; set; }
        /// <summary>Also look for matching 2D drawings (e.g. .SLDDRW) beside each part/assembly and link them to the same item.</summary>
        public bool IncludeDrawings { get; set; } = true;
        /// <summary>Changes for individual files, keyed by full path or file name, case-insensitively.</summary>
        public Dictionary<string, BulkItemOverride> Overrides { get; set; } =
            new Dictionary<string, BulkItemOverride>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class BulkUploadItem
    {
        public string FileName { get; set; } = "";
        public string PartNumber { get; set; } = "";
        public string Folder { get; set; } = "";
        public int DocId { get; set; }
    }

    public sealed class BulkUploadOutcome
    {
        public List<BulkUploadItem> CheckedIn { get; } = new List<BulkUploadItem>();
        public List<string> Skipped { get; } = new List<string>();
        public List<string> Errors { get; } = new List<string>();
        public bool Ok => Errors.Count == 0;

        public string Summary()
        {
            var lines = new List<string>();
            if (CheckedIn.Count > 0) lines.Add("Checked in " + CheckedIn.Count + " file(s).");
            if (Skipped.Count > 0) lines.Add("Skipped: " + string.Join(", ", Skipped));
            if (Errors.Count > 0) lines.Add("Errors: " + string.Join(", ", Errors));
            return lines.Count == 0 ? "Nothing was uploaded." : string.Join(Environment.NewLine, lines);
        }
    }

    /// <summary>What to do with one file when an assembly tree is cloned.</summary>
    public enum CopyTreeAction { Copy, Reuse, Replace }

    /// <summary>A per-file choice for a clone; the default copies the file with a new part number.</summary>
    public sealed class CopyTreeItemOverride
    {
        public CopyTreeAction Action { get; set; } = CopyTreeAction.Copy;
        public string NewPartNumber { get; set; } = "";
        public string NewFileName { get; set; } = "";
        /// <summary>Kosha folder for this file alone; empty uses <see cref="CopyTreeOptions.TargetKoshaFolder"/>.</summary>
        public string TargetFolder { get; set; } = "";
        /// <summary>For <see cref="CopyTreeAction.Replace"/>: the existing local file the copy should reference.</summary>
        public string ReplacePath { get; set; } = "";
        public string Description { get; set; } = "";
    }

    /// <summary>How to clone an assembly and its children into Kosha with new part numbers.</summary>
    public sealed class CopyTreeOptions
    {
        public string TargetKoshaFolder { get; set; } = "Kosha";
        public string PartNumberPrefix { get; set; } = "";
        public string ProjectCode { get; set; } = "";
        public string Comment { get; set; } = "";
        /// <summary>Also copy a matching 2D drawing beside each model, with its model reference remapped.</summary>
        public bool CopySiblingDrawings { get; set; } = true;
        public bool KeepCheckedOut { get; set; }
        public Dictionary<string, CopyTreeItemOverride> Overrides { get; } =
            new Dictionary<string, CopyTreeItemOverride>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class CopyTreeItem
    {
        public string SourcePath { get; set; } = "";
        public string SourceFileName { get; set; } = "";
        public string Path { get; set; } = "";
        public string FileName { get; set; } = "";
        public string Folder { get; set; } = "";
        public string PartNumber { get; set; } = "";
        public int DocId { get; set; }
        public bool IsDrawing { get; set; }
    }

    public sealed class CopyTreeOutcome
    {
        public List<CopyTreeItem> Copied { get; } = new List<CopyTreeItem>();
        public List<string> Reused { get; } = new List<string>();
        public List<string> Skipped { get; } = new List<string>();
        public List<string> Errors { get; } = new List<string>();
        public bool Ok => Errors.Count == 0;

        public string Summary()
        {
            var lines = new List<string>();
            if (Copied.Count > 0)
                lines.Add("Copied and checked in " + Copied.Count + " file(s): " +
                          string.Join(", ", Copied.Select(x => x.FileName)));
            if (Reused.Count > 0) lines.Add("Reused: " + string.Join(", ", Reused));
            if (Skipped.Count > 0) lines.Add("Skipped: " + string.Join(", ", Skipped));
            if (Errors.Count > 0) lines.Add("Errors: " + string.Join(", ", Errors));
            return lines.Count == 0 ? "Nothing was copied." : string.Join(Environment.NewLine, lines);
        }
    }

    public sealed class RenameOrMoveOutcome
    {
        public int DocumentId { get; set; }
        public string OldPath { get; set; } = "";
        public string NewPath { get; set; } = "";
        public string FileName { get; set; } = "";
        public string Folder { get; set; } = "";
        public string PartNumber { get; set; } = "";
        /// <summary>Parent assembly files whose references were repointed to the new file.</summary>
        public List<string> UpdatedReferences { get; } = new List<string>();
        public List<string> Skipped { get; } = new List<string>();
        public List<string> Errors { get; } = new List<string>();
        public bool Ok => Errors.Count == 0;

        public string Summary()
        {
            var lines = new List<string>();
            lines.Add(string.IsNullOrEmpty(FileName) ? "The file was renamed or moved."
                : "Renamed or moved " + FileName + ".");
            if (UpdatedReferences.Count > 0)
                lines.Add("Updated the references in: " + string.Join(", ", UpdatedReferences));
            if (Skipped.Count > 0) lines.Add("Skipped: " + string.Join(", ", Skipped));
            if (Errors.Count > 0) lines.Add("Errors: " + string.Join(", ", Errors));
            return string.Join(Environment.NewLine, lines);
        }
    }

    /// <summary>
    /// The shared CAD workflow. Call it from the CAD program's main (UI) thread: awaits resume on that
    /// thread, so every <see cref="ICadHost"/> call stays on it while network work runs in the background.
    /// </summary>
    public sealed class CadSession
    {
        readonly ICadHost host;
        readonly KoshaApiClient api;
        readonly KoshaSettings settings;
        readonly IUserPrompts prompts;
        UserInfo me;

        public CadSession(ICadHost host, KoshaApiClient api, KoshaSettings settings, IUserPrompts prompts)
        {
            this.host = host ?? throw new ArgumentNullException(nameof(host));
            this.api = api ?? throw new ArgumentNullException(nameof(api));
            this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
            this.prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
        }

        public ICadHost Host => host;
        public KoshaSettings Settings => settings;
        public string KeepFolder { get; set; } = LocalFiles.DefaultKeepFolder;

        public async Task<UserInfo> SignInAsync(string username, string password)
        {
            me = await api.SignInAsync(username, password);
            return me;
        }

        public void SignOut()
        {
            settings.Token = "";
            me = null;
        }

        async Task<int> MyIdAsync()
        {
            if (me == null) me = await api.MeAsync();
            return me?.Id ?? -1;
        }

        public string WebUrl(DocumentState st) =>
            settings.ServerUrl.TrimEnd('/') + (st?.IsInKosha == true ? "/#/doc/" + st.Status.Id : "/");

        // ------------------------------------------------------------------ status
        public async Task<DocumentState> DescribeAsync(CadDocument doc)
        {
            var st = new DocumentState { Document = doc };
            if (doc == null)
            {
                st.Message = "Open a part, assembly or drawing to work with Kosha.";
                return st;
            }
            st.Title = doc.IsSaved ? doc.FileName : doc.Title;
            st.Properties = CopyProperties(host.ReadProperties(doc));
            if (!doc.IsSaved)
            {
                st.Message = "Save the document inside your workspace folder (" + settings.WorkspaceRoot + ") first.";
                return st;
            }
            string folder = settings.KoshaFolderFor(doc.Path);
            if (folder == null)
            {
                st.Message = "This file is outside your Kosha workspace. Save it in a sub-folder of " + settings.WorkspaceRoot + ".";
                return st;
            }
            st.Folder = folder;
            var props = st.Properties;
            st.PartNumber = PartNumbers.PartNumberOf(props, doc.Path);
            st.Description = PartNumbers.DescriptionOf(props, doc.Path);
            st.Material = FirstNonEmpty(host.ReadMaterial(doc), PartNumbers.Pick(props, PartNumbers.MaterialKeys));
            st.CanOpenInBrowser = true;

            st.Status = await api.StatusAsync(folder, doc.FileName);
            if (!st.Status.Exists)
            {
                st.Message = "Not in Kosha yet." + Environment.NewLine + "Press Check in to add it as revision A.";
                st.CanCheckIn = true;
                st.Warning = await SimilarPartWarningAsync(doc);
                return st;
            }
            int myId = await MyIdAsync();
            var s = st.Status;
            st.CheckedOutToMe = s.CheckedOutBy.HasValue && s.CheckedOutBy.Value == myId;
            string who = s.CheckedOutBy == null ? "Not checked out" : st.CheckedOutToMe ? "Checked out to you" : "Checked out by " + s.CheckedOutName;
            st.Message = string.Format(CultureInfo.InvariantCulture, "Revision {0} · {1} · version {2}{3}{4}",
                s.Revision, s.StateLabel, s.Version, Environment.NewLine, who);
            var checkout = s.Action("checkout");
            st.CanCheckOut = checkout.Ok;
            st.CanCheckIn = st.CheckedOutToMe;
            st.CanUndo = st.CheckedOutToMe;
            st.CanGetLatest = !st.CheckedOutToMe;
            if (!st.CheckedOutToMe && LocalDiffers(doc.Path, s.LatestSha))
                st.Warning = "Your local copy is different from the latest version in Kosha. Use Get latest version before editing.";
            else if (!checkout.Ok && !st.CheckedOutToMe)
                st.Warning = checkout.Why ?? "";
            return st;
        }

        static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";

        static bool LocalDiffers(string path, string latestSha)
        {
            if (string.IsNullOrEmpty(latestSha) || !File.Exists(path)) return false;
            try { return !string.Equals(KoshaApiClient.Sha256File(path), latestSha, StringComparison.OrdinalIgnoreCase); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return false; }
        }

        async Task<string> SimilarPartWarningAsync(CadDocument doc)
        {
            if (doc.Kind != CadDocumentKind.Part) return "";
            var p = host.ReadPhysical(doc);
            if (p == null || p.VolumeMm3 <= 0 || p.BoxMm == null || p.BoxMm.Length < 3) return "";
            try
            {
                var sim = await api.SimilarAsync(p.BoxMm[0], p.BoxMm[1], p.BoxMm[2], p.VolumeMm3, p.AreaMm2);
                var top = sim.OrderByDescending(x => x.Score).FirstOrDefault();
                return top == null ? "" : string.Format(CultureInfo.InvariantCulture,
                    "A very similar part already exists: {0} {1} ({2:P0} match). Consider reusing it instead of a new part.",
                    top.PartNumber, top.Description, top.Score);
            }
            catch (KoshaException)
            {
                return "";   // the warning is a help, never a blocker
            }
        }

        // ----------------------------------------------------------------- actions
        public async Task<string> NextNumberAsync(CadDocument doc, string prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix)) return "";
            settings.PartNumberPrefix = prefix.Trim();
            string pn = await api.NextPartNumberAsync(settings.PartNumberPrefix);
            if (doc != null && !string.IsNullOrEmpty(pn)) host.WriteProperty(doc, "PartNo", pn);
            return pn;
        }

        public async Task CheckOutAsync(DocumentState st)
        {
            var doc = st.Document;
            if (LocalDiffers(doc.Path, st.Status?.LatestSha) &&
                !prompts.Confirm("Check out", "Your local copy is not the latest version in Kosha. Check out anyway? " +
                                              "(Use Get latest version first to avoid working on an old copy.)"))
                return;
            await api.CheckOutAsync(st.Folder, doc.FileName);
            LocalFiles.SetReadOnly(doc.Path, false);
        }

        public async Task UndoCheckOutAsync(DocumentState st)
        {
            if (st.Status == null || !st.Status.Exists) return;
            if (!prompts.Confirm("Undo check-out", "Unlock the file without checking in? Your local edits stay in the file on this PC, " +
                                                   "but Kosha keeps the last checked-in version."))
                return;
            await api.UndoCheckOutAsync(st.Status.Id);
            LocalFiles.SetReadOnly(st.Document.Path, true);
        }

        /// <summary>Replaces the local copy with Kosha's latest version. The old local file is kept in <see cref="KeepFolder"/>.</summary>
        public async Task<string> GetLatestAsync(DocumentState st)
        {
            if (st.Status == null || !st.Status.Exists) return "";
            var doc = st.Document;
            if (!prompts.Confirm("Get latest version", "Replace your local copy with the latest version in Kosha? " + host.ProgramName +
                                                       " closes the document and opens it again. Your current local file is kept in " + KeepFolder + "."))
                return "";
            byte[] bytes = await api.DownloadAsync(st.Status.Id, st.Status.LatestSha);   // verified before anything is touched
            string path = doc.Path;
            var kind = doc.Kind;
            host.Close(doc);
            string kept = LocalFiles.ReplaceKeepingOld(path, bytes, KeepFolder);
            LocalFiles.SetReadOnly(path, true);
            host.Open(path, kind);
            return kept;
        }

        public Task<CheckinOutcome> CheckInAsync(DocumentState st, string partNumber, string description, string comment,
                                                 bool keepCheckedOut, bool withComponents) =>
            CheckInTreeCoreAsync(st, partNumber, description, comment, keepCheckedOut,
                                 selectedPaths: null, overrideFolder: null, includeChildren: withComponents);

        /// <summary>
        /// Checks in the open document and the children the person picked. <paramref name="selectedPaths"/> null means
        /// every referenced document; <paramref name="overrideFolder"/> is the folder chosen in the Task Pane for the
        /// open document (and for selected children that live outside the workspace).
        /// </summary>
        public Task<CheckinOutcome> CheckInTreeAsync(DocumentState st, string partNumber, string description, string comment,
                                                     bool keepCheckedOut, IEnumerable<string> selectedPaths = null,
                                                     string overrideFolder = null) =>
            CheckInTreeCoreAsync(st, partNumber, description, comment, keepCheckedOut,
                                 selectedPaths, overrideFolder, includeChildren: true);

        async Task<CheckinOutcome> CheckInTreeCoreAsync(DocumentState st, string partNumber, string description, string comment,
                                                       bool keepCheckedOut, IEnumerable<string> selectedPaths,
                                                       string overrideFolder, bool includeChildren)
        {
            if (st == null || st.Document == null)
                throw new KoshaException("No document is open, so nothing was checked in.", 0, "no_document");
            var doc = st.Document;
            if (!string.IsNullOrWhiteSpace(partNumber)) host.WriteProperty(doc, "PartNo", partNumber.Trim().ToUpperInvariant());
            if (!string.IsNullOrWhiteSpace(description)) host.WriteProperty(doc, "Description", description.Trim());
            if (host.HasUnsavedChanges(doc) && !host.Save(doc))
                throw new KoshaException(host.ProgramName + " could not save the document, so nothing was checked in.", 0, "save_failed");

            string rootFolder = string.IsNullOrWhiteSpace(overrideFolder) ? st.Folder : NormalizeKoshaFolder(overrideFolder);
            var selected = SelectionSet(selectedPaths);
            var outcome = new CheckinOutcome();
            if (includeChildren && doc.Kind == CadDocumentKind.Assembly)
            {
                int myId = await MyIdAsync();
                var references = host.ReferencedDocumentsDeepestFirst(doc) ?? new List<CadDocument>();
                foreach (var comp in references)
                {
                    if (comp == null || SamePath(comp, doc)) continue;
                    if (selected != null && !IsSelected(comp, selected)) continue;
                    string cfolder = settings.KoshaFolderFor(comp.Path);
                    if (cfolder == null)
                    {
                        // an explicitly selected file from outside the workspace can go to the chosen folder
                        if (selected == null || string.IsNullOrWhiteSpace(overrideFolder))
                        {
                            outcome.Skipped.Add(comp.FileName + " (outside the workspace)");
                            continue;
                        }
                        cfolder = rootFolder;
                    }
                    var cs = await api.StatusAsync(cfolder, comp.FileName);
                    bool mine = cs.Exists && cs.CheckedOutBy.HasValue && cs.CheckedOutBy.Value == myId;
                    if (cs.Exists && !mine) continue;      // unchanged in Kosha, or someone else's
                    if (host.HasUnsavedChanges(comp) && !host.Save(comp))
                    {
                        outcome.Skipped.Add(comp.FileName + " (could not be saved)");
                        continue;
                    }
                    await CheckInOneAsync(comp, cfolder, comment, isActive: false, keep: false);
                    outcome.AlsoCheckedIn.Add(comp.FileName);
                }
            }
            outcome.Result = await CheckInOneAsync(doc, rootFolder, comment, isActive: true, keep: keepCheckedOut);
            outcome.Writeback = outcome.Result?.Writeback ?? new Dictionary<string, string>();
            return outcome;
        }

        async Task<DocStatus> CheckInOneAsync(CadDocument doc, string folder, string comment, bool isActive, bool keep)
        {
            var raw = host.ReadProperties(doc) ?? new Dictionary<string, string>();

            // every custom property the designer typed travels to Kosha, with its name and casing kept;
            // the server maps the standard ones and keeps the rest on the item, so nothing is lost
            var props = new Dictionary<string, string>();
            foreach (var kv in raw)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value)) continue;
                props[kv.Key] = kv.Value.Trim();
            }
            string partNumber = PartNumbers.PartNumberOf(raw, doc.Path);
            string description = PartNumbers.DescriptionOf(raw, doc.Path);
            if (partNumber.Length > 0 || !HasProperty(props, "part_number")) props["part_number"] = partNumber;
            if (description.Length > 0 || !HasProperty(props, "description")) props["description"] = description;
            string material = FirstNonEmpty(host.ReadMaterial(doc), PartNumbers.Pick(raw, PartNumbers.MaterialKeys));
            if (material.Length > 0) props["material"] = material;
            var phys = doc.Kind == CadDocumentKind.Drawing ? null : host.ReadPhysical(doc);
            if (phys != null && phys.MassKg > 0) props["weight"] = phys.MassKg.ToString("0.###", CultureInfo.InvariantCulture);
            foreach (var k in new[] { "Finish", "Vendor" })
            {
                // the server understands either spelling; keep the lower-case aliases the add-in always sent
                string v = PartNumbers.Pick(raw, new[] { k });
                string lower = k.ToLowerInvariant();
                if (v.Length > 0 && !props.ContainsKey(lower)) props[lower] = v;
            }
            var pdfHost = host as ICadHostPdf;
            var request = new CheckinRequest
            {
                Folder = folder,
                FileName = doc.FileName,
                File = host.ReadFileBytes(doc),
                Properties = props,
                PreviewPng = isActive || doc.Kind == CadDocumentKind.Drawing ? host.ExportPreviewPng(doc) : null,
                MeshStl = settings.ExportMesh && doc.Kind != CadDocumentKind.Drawing ? host.ExportMeshStl(doc) : null,
                DrawingPdf = doc.Kind == CadDocumentKind.Drawing && pdfHost != null ? pdfHost.ExportDrawingPdf(doc) : null,
                Comment = comment ?? "",
                KeepCheckedOut = isActive && keep,
                Configuration = host.ActiveConfiguration(doc) ?? "",
                Source = host.ProgramName,
            };
            if (doc.Kind == CadDocumentKind.Assembly)
                request.Structure = host.ReadStructure(doc).Select(ToLine).ToList();
            if (request.File == null || request.File.Length == 0)
                throw new KoshaException("Could not read " + doc.FileName + " from disk, so it was not checked in.", 0, "read_failed");
            var result = await api.CheckInAsync(request);
            // A checked-in file is read-only, so changing it then would make the local fingerprint differ from
            // Kosha's. Write the values back only while it stays checked out to the designer.
            if (request.KeepCheckedOut && result != null && result.Writeback != null && result.Writeback.Count > 0)
                ApplyWriteback(doc, result.Writeback);
            if (!request.KeepCheckedOut) LocalFiles.SetReadOnly(doc.Path, true);
            return result;
        }

        // ------------------------------------------------------- properties and writeback
        /// <summary>Writes the given property values into the document and saves it when the CAD program can.</summary>
        public Task SavePropertiesAsync(CadDocument doc, IDictionary<string, string> props)
        {
            if (doc != null && props != null)
            {
                foreach (var kv in props)
                    if (!string.IsNullOrWhiteSpace(kv.Key)) host.WriteProperty(doc, kv.Key, kv.Value ?? "");
                if (host.HasUnsavedChanges(doc)) host.Save(doc);   // best effort: the values stay in memory if it fails
            }
            return Task.CompletedTask;
        }

        /// <summary>
        /// Fetches the property values Kosha wants in the file and writes them into an editable local copy.
        /// A checked-in file is read-only, so it is left untouched until it is checked out.
        /// </summary>
        public async Task<Dictionary<string, string>> SyncWritebackPropertiesAsync(CadDocument doc, int documentId)
        {
            var writeback = await api.WritebackAsync(documentId) ?? new Dictionary<string, string>();
            if (doc != null && writeback.Count > 0 && !LocalFiles.IsReadOnly(doc.Path))
                ApplyWriteback(doc, writeback);
            return writeback;
        }

        // ------------------------------------------------------------- assembly tree
        /// <summary>
        /// Every referenced document (deepest first) and the open document last, with the properties, Kosha
        /// folder, revision and the actions allowed on each. Nothing is changed.
        /// </summary>
        public async Task<List<AssemblyNodeState>> InspectAssemblyTreeAsync(CadDocument doc)
        {
            var nodes = new List<AssemblyNodeState>();
            if (doc == null) return nodes;
            int myId = await MyIdAsync();
            foreach (var d in TreeDocuments(doc))
                nodes.Add(await DescribeNodeAsync(d, SamePath(d, doc), myId));
            return nodes;
        }

        async Task<AssemblyNodeState> DescribeNodeAsync(CadDocument d, bool isRoot, int myId)
        {
            var props = CopyProperties(host.ReadProperties(d));
            string folder = settings.KoshaFolderFor(d.Path);
            var node = new AssemblyNodeState
            {
                Document = d,
                Path = d.Path,
                FileName = d.FileName,
                Kind = d.Kind,
                IsRoot = isRoot,
                KoshaFolder = folder ?? "",
                InWorkspace = folder != null,
                Properties = props,
                PartNumber = PartNumbers.PartNumberOf(props, d.Path),
                Description = PartNumbers.DescriptionOf(props, d.Path),
                Material = FirstNonEmpty(host.ReadMaterial(d), PartNumbers.Pick(props, PartNumbers.MaterialKeys)),
                HasUnsavedChanges = host.HasUnsavedChanges(d),
            };
            if (folder == null) return node;

            var status = await api.StatusAsync(folder, d.FileName);
            if (status == null || !status.Exists)
            {
                node.CanCheckIn = true;   // a file in the workspace can be added to Kosha
                return node;
            }
            node.ExistsInKosha = true;
            node.DocId = status.Id;
            node.Revision = status.Revision ?? "";
            node.State = status.State ?? "";
            node.StateLabel = status.StateLabel ?? "";
            node.CheckedOutToMe = status.CheckedOutBy.HasValue && status.CheckedOutBy.Value == myId;
            node.CheckedOutByName = status.CheckedOutName ?? "";
            node.CanCheckOut = status.Action("checkout").Ok;
            node.CanCheckIn = node.CheckedOutToMe;
            node.CanUndo = node.CheckedOutToMe;
            node.CanGetLatest = !node.CheckedOutToMe;
            return node;
        }

        /// <summary>
        /// Checks out the open document and the documents it references. With <paramref name="selectedPaths"/>
        /// only those files are touched; without it, every file of the tree that is in Kosha is checked out.
        /// </summary>
        public async Task<TreeActionOutcome> CheckOutTreeAsync(CadDocument doc, IEnumerable<string> selectedPaths = null)
        {
            var outcome = new TreeActionOutcome();
            if (doc == null) { outcome.Errors.Add("No document is open."); return outcome; }
            var selected = SelectionSet(selectedPaths);
            int myId = await MyIdAsync();
            foreach (var d in TreeDocuments(doc))
            {
                if (!IsSelected(d, selected)) continue;
                string folder = settings.KoshaFolderFor(d.Path);
                if (folder == null) { outcome.Skipped.Add(d.FileName + " (outside the workspace)"); continue; }
                DocStatus status;
                try { status = await api.StatusAsync(folder, d.FileName); }
                catch (KoshaException ex) { outcome.Errors.Add(d.FileName + ": " + ex.Message); continue; }
                if (status == null || !status.Exists) { outcome.Skipped.Add(d.FileName + " (not in Kosha yet)"); continue; }
                if (status.CheckedOutBy.HasValue)
                {
                    if (status.CheckedOutBy.Value == myId)
                    {
                        LocalFiles.SetReadOnly(d.Path, false);
                        outcome.Succeeded.Add(d.FileName);
                    }
                    else
                    {
                        outcome.Skipped.Add(d.FileName + " (checked out by " +
                                            (string.IsNullOrEmpty(status.CheckedOutName) ? "someone else" : status.CheckedOutName) + ")");
                    }
                    continue;
                }
                var action = status.Action("checkout");
                if (!action.Ok)
                {
                    outcome.Skipped.Add(d.FileName + " (" + (string.IsNullOrEmpty(action.Why) ? "check-out is not allowed" : action.Why) + ")");
                    continue;
                }
                try
                {
                    await api.CheckOutAsync(folder, d.FileName);
                    LocalFiles.SetReadOnly(d.Path, false);
                    outcome.Succeeded.Add(d.FileName);
                }
                catch (KoshaException ex) { outcome.Errors.Add(d.FileName + ": " + ex.Message); }
            }
            return outcome;
        }

        /// <summary>Unlocks every document of the tree that is checked out to the signed-in user and makes it read-only again.</summary>
        public async Task<TreeActionOutcome> UndoCheckOutTreeAsync(CadDocument doc, IEnumerable<string> selectedPaths = null)
        {
            var outcome = new TreeActionOutcome();
            if (doc == null) { outcome.Errors.Add("No document is open."); return outcome; }
            var selected = SelectionSet(selectedPaths);
            int myId = await MyIdAsync();
            foreach (var d in TreeDocuments(doc))
            {
                if (!IsSelected(d, selected)) continue;
                string folder = settings.KoshaFolderFor(d.Path);
                if (folder == null) { outcome.Skipped.Add(d.FileName + " (outside the workspace)"); continue; }
                DocStatus status;
                try { status = await api.StatusAsync(folder, d.FileName); }
                catch (KoshaException ex) { outcome.Errors.Add(d.FileName + ": " + ex.Message); continue; }
                if (status == null || !status.Exists) { outcome.Skipped.Add(d.FileName + " (not in Kosha yet)"); continue; }
                if (!status.CheckedOutBy.HasValue || status.CheckedOutBy.Value != myId)
                {
                    outcome.Skipped.Add(d.FileName + " (not checked out to you)");
                    continue;
                }
                try
                {
                    await api.UndoCheckOutAsync(status.Id);
                    LocalFiles.SetReadOnly(d.Path, true);
                    outcome.Succeeded.Add(d.FileName);
                }
                catch (KoshaException ex) { outcome.Errors.Add(d.FileName + ": " + ex.Message); }
            }
            return outcome;
        }

        /// <summary>
        /// Replaces the local copies of the tree that differ from Kosha's latest version. The old files are kept
        /// in <see cref="KeepFolder"/>; the open document is closed and opened again around its replacement.
        /// Documents checked out to anyone are left alone.
        /// </summary>
        public async Task<TreeActionOutcome> GetLatestTreeAsync(CadDocument doc, IEnumerable<string> selectedPaths = null)
        {
            var outcome = new TreeActionOutcome();
            if (doc == null) { outcome.Errors.Add("No document is open."); return outcome; }
            var selected = SelectionSet(selectedPaths);
            foreach (var d in TreeDocuments(doc))
            {
                if (!IsSelected(d, selected)) continue;
                string folder = settings.KoshaFolderFor(d.Path);
                if (folder == null) { outcome.Skipped.Add(d.FileName + " (outside the workspace)"); continue; }
                DocStatus status;
                try { status = await api.StatusAsync(folder, d.FileName); }
                catch (KoshaException ex) { outcome.Errors.Add(d.FileName + ": " + ex.Message); continue; }
                if (status == null || !status.Exists) { outcome.Skipped.Add(d.FileName + " (not in Kosha yet)"); continue; }
                if (status.CheckedOutBy.HasValue) { outcome.Skipped.Add(d.FileName + " (checked out)"); continue; }
                if (selected == null && File.Exists(d.Path) && !LocalDiffers(d.Path, status.LatestSha))
                    continue;   // already the latest
                try
                {
                    byte[] bytes = await api.DownloadAsync(status.Id, status.LatestSha);   // verified first
                    bool isOpen = SamePath(d, doc);
                    if (isOpen) host.Close(d);
                    try
                    {
                        LocalFiles.ReplaceKeepingOld(d.Path, bytes, KeepFolder);
                        LocalFiles.SetReadOnly(d.Path, true);
                    }
                    finally
                    {
                        if (isOpen) host.Open(d.Path, d.Kind);   // never leave the designer without a document
                    }
                    outcome.Succeeded.Add(d.FileName);
                }
                catch (KoshaException ex) { outcome.Errors.Add(d.FileName + ": " + ex.Message); }
                catch (IOException ex) { outcome.Errors.Add(d.FileName + ": " + ex.Message); }
                catch (UnauthorizedAccessException ex) { outcome.Errors.Add(d.FileName + ": " + ex.Message); }
            }
            return outcome;
        }

        // ---------------------------------------------------------------- clone tree
        sealed class CopyPlanItem
        {
            public CadDocument Document;
            public CopyTreeItemOverride Override;
            public string Folder;
            public string FileName;
            public string TargetPath;
            public bool IsRoot;
        }

        /// <summary>
        /// Copies the open document and its children into a Kosha folder with new part numbers, deepest first, so
        /// every copied assembly points at its copies rather than at the originals. A file can instead be marked
        /// Reuse (keep the existing reference) or Replace (point at another existing local file).
        /// </summary>
        public async Task<CopyTreeOutcome> CopyTreeAsync(CadDocument doc, CopyTreeOptions opts)
        {
            var outcome = new CopyTreeOutcome();
            if (doc == null) { outcome.Errors.Add("No document is open."); return outcome; }
            opts = opts ?? new CopyTreeOptions();
            string defaultFolder = NormalizeKoshaFolder(opts.TargetKoshaFolder);
            var refHost = host as ICadHostReferences;
            var tree = TreeDocuments(doc);
            var plans = new List<CopyPlanItem>();
            var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var targetPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // plan first, so a file name that would overwrite another file stops the copy before anything is written
            foreach (var d in tree)
            {
                var over = FindCopyOverride(opts.Overrides, d.Path, d.FileName);
                var action = over == null ? CopyTreeAction.Copy : over.Action;
                if (action == CopyTreeAction.Reuse)
                {
                    outcome.Reused.Add(d.FileName);
                    continue;
                }
                if (action == CopyTreeAction.Replace)
                {
                    string replacement = over == null ? "" : (over.ReplacePath ?? "").Trim();
                    if (replacement.Length == 0 || !File.Exists(replacement))
                    {
                        outcome.Errors.Add(d.FileName + ": the replacement file" +
                                           (replacement.Length > 0 ? " " + replacement : "") + " was not found.");
                        continue;
                    }
                    replacements[d.Path] = replacement;
                    continue;
                }
                string folder = over != null && !string.IsNullOrWhiteSpace(over.TargetFolder)
                    ? NormalizeKoshaFolder(over.TargetFolder) : defaultFolder;
                string fileName = over != null && !string.IsNullOrWhiteSpace(over.NewFileName)
                    ? Path.GetFileName(over.NewFileName.Trim()) : d.FileName;
                string targetPath = settings.LocalPathFor(folder, fileName);
                if (string.IsNullOrEmpty(targetPath))
                {
                    outcome.Errors.Add(d.FileName + ": the workspace folder is not set.");
                    continue;
                }
                if (PathsEqual(targetPath, d.Path))
                {
                    outcome.Errors.Add(d.FileName + ": the copy would overwrite the original. Choose another Kosha folder.");
                    continue;
                }
                if (!targetPaths.Add(targetPath))
                {
                    outcome.Errors.Add(fileName + ": two files of the tree would be written to the same place.");
                    continue;
                }
                if (File.Exists(targetPath))
                {
                    outcome.Errors.Add(fileName + ": a file already exists in " + folder + ". Choose another folder or name.");
                    continue;
                }
                plans.Add(new CopyPlanItem
                {
                    Document = d, Override = over, Folder = folder, FileName = fileName,
                    TargetPath = targetPath, IsRoot = SamePath(d, doc),
                });
            }

            var copiedFrom = new Dictionary<string, string>(replacements, StringComparer.OrdinalIgnoreCase);
            var seenDrawings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var originalActive = host.ActiveDocument;
            try
            {
                foreach (var plan in plans)
                {
                    if (!File.Exists(plan.Document.Path))
                    {
                        outcome.Errors.Add(plan.Document.FileName + " is no longer on disk.");
                        continue;
                    }
                    string partNumber = plan.Override != null && !string.IsNullOrWhiteSpace(plan.Override.NewPartNumber)
                        ? plan.Override.NewPartNumber.Trim().ToUpperInvariant() : "";
                    if (partNumber.Length == 0)
                    {
                        try { partNumber = (await api.NextPartNumberAsync(opts.PartNumberPrefix ?? "") ?? "").Trim().ToUpperInvariant(); }
                        catch (KoshaException ex) { outcome.Errors.Add(plan.Document.FileName + ": " + ex.Message); continue; }
                    }
                    if (partNumber.Length == 0)
                    {
                        outcome.Errors.Add(plan.Document.FileName + ": Kosha returned no part number.");
                        continue;
                    }
                    var childMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in copiedFrom)
                        if (!PathsEqual(kv.Key, kv.Value)) childMap[kv.Key] = kv.Value;
                    try
                    {
                        string dir = Path.GetDirectoryName(plan.TargetPath);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        bool copied = refHost != null
                            ? refHost.CopyDocument(plan.Document.Path, plan.TargetPath, childMap)
                            : CopyFile(plan.Document.Path, plan.TargetPath);
                        if (!copied || !File.Exists(plan.TargetPath))
                        {
                            outcome.Errors.Add(plan.FileName + " could not be copied.");
                            continue;
                        }
                        // a copy of a checked-in file can inherit the read-only flag; it must be writable
                        LocalFiles.SetReadOnly(plan.TargetPath, false);
                    }
                    catch (IOException ex) { outcome.Errors.Add(plan.Document.FileName + ": " + ex.Message); continue; }
                    catch (UnauthorizedAccessException ex) { outcome.Errors.Add(plan.Document.FileName + ": " + ex.Message); continue; }
                    catch (Exception ex) { outcome.Errors.Add(plan.Document.FileName + ": " + ex.Message); continue; }

                    copiedFrom[plan.Document.Path] = plan.TargetPath;
                    string description = plan.Override != null && !string.IsNullOrWhiteSpace(plan.Override.Description)
                        ? plan.Override.Description.Trim()
                        : PartNumbers.DescriptionOf(host.ReadProperties(plan.Document), plan.Document.Path);
                    var item = await CopyTreeOneAsync(plan.Document, plan.TargetPath, plan.Folder, plan.FileName,
                        partNumber, description, plan.IsRoot, opts, outcome);
                    if (item == null) continue;
                    outcome.Copied.Add(item);
                    if (opts.CopySiblingDrawings && plan.Document.Kind != CadDocumentKind.Drawing)
                        await CopySiblingDrawingAsync(plan.Document, plan.TargetPath, plan.Folder, partNumber,
                            description, opts, outcome, seenDrawings, refHost);
                }
            }
            finally
            {
                if (originalActive != null && !string.IsNullOrEmpty(originalActive.Path) &&
                    !SamePath(originalActive, doc) && File.Exists(originalActive.Path))
                {
                    try { host.Open(originalActive.Path, originalActive.Kind); } catch (Exception) { }
                }
                else if (doc != null && !string.IsNullOrEmpty(doc.Path) && File.Exists(doc.Path))
                {
                    try { host.Open(doc.Path, doc.Kind); } catch (Exception) { }
                }
            }
            return outcome;
        }

        async Task<CopyTreeItem> CopyTreeOneAsync(CadDocument source, string targetPath, string folder, string fileName,
                                                   string partNumber, string description, bool isRoot,
                                                   CopyTreeOptions opts, CopyTreeOutcome outcome)
        {
            CadDocument copy = null;
            try
            {
                try { copy = host.Open(targetPath, source.Kind); } catch (Exception) { copy = null; }
                DocStatus status;
                if (copy != null)
                {
                    host.WriteProperty(copy, "Number", partNumber);
                    host.WriteProperty(copy, "PartNo", partNumber);
                    if (!string.IsNullOrWhiteSpace(description)) host.WriteProperty(copy, "Description", description);
                    if (!string.IsNullOrWhiteSpace(opts.ProjectCode)) host.WriteProperty(copy, "Project", opts.ProjectCode.Trim());
                    if (host.HasUnsavedChanges(copy) && !host.Save(copy))
                    {
                        outcome.Errors.Add(fileName + " could not be saved after its properties were written.");
                        return null;
                    }
                    status = await CheckInOneAsync(copy, folder, opts.Comment ?? "", isActive: isRoot,
                                                   keep: isRoot && opts.KeepCheckedOut);
                }
                else
                {
                    var props = new Dictionary<string, string>
                    {
                        ["Number"] = partNumber,
                        ["PartNo"] = partNumber,
                        ["part_number"] = partNumber,
                    };
                    if (!string.IsNullOrWhiteSpace(description)) props["description"] = description;
                    if (!string.IsNullOrWhiteSpace(opts.ProjectCode)) props["Project"] = opts.ProjectCode.Trim();
                    status = await api.CheckInAsync(new CheckinRequest
                    {
                        Folder = folder,
                        FileName = fileName,
                        File = File.ReadAllBytes(targetPath),
                        Properties = props,
                        Comment = opts.Comment ?? "",
                        KeepCheckedOut = isRoot && opts.KeepCheckedOut,
                        Source = host.ProgramName,
                    });
                    if (!(isRoot && opts.KeepCheckedOut)) LocalFiles.SetReadOnly(targetPath, true);
                }
                if (status == null)
                {
                    outcome.Errors.Add(fileName + ": Kosha sent no answer.");
                    return null;
                }
                return new CopyTreeItem
                {
                    SourcePath = source.Path, SourceFileName = source.FileName, Path = targetPath,
                    FileName = string.IsNullOrEmpty(status.FileName) ? fileName : status.FileName,
                    Folder = folder, PartNumber = partNumber, DocId = status.Id,
                    IsDrawing = source.Kind == CadDocumentKind.Drawing,
                };
            }
            catch (KoshaException ex) { outcome.Errors.Add(fileName + ": " + ex.Message); return null; }
            catch (IOException ex) { outcome.Errors.Add(fileName + ": " + ex.Message); return null; }
            catch (UnauthorizedAccessException ex) { outcome.Errors.Add(fileName + ": " + ex.Message); return null; }
            catch (Exception ex) { outcome.Errors.Add(fileName + ": " + ex.Message); return null; }
            finally
            {
                if (copy != null)
                {
                    try { host.Close(copy); } catch (Exception) { }
                }
            }
        }

        async Task CopySiblingDrawingAsync(CadDocument model, string modelTargetPath, string folder, string partNumber,
                                            string description, CopyTreeOptions opts, CopyTreeOutcome outcome,
                                            HashSet<string> seenDrawings, ICadHostReferences refHost)
        {
            string source = FindSiblingDrawing(model.Path);
            if (string.IsNullOrEmpty(source) || !seenDrawings.Add(source)) return;
            string name = Path.GetFileName(source);
            string target = settings.LocalPathFor(folder, name);
            if (string.IsNullOrEmpty(target))
            {
                outcome.Errors.Add(name + ": the workspace folder is not set.");
                return;
            }
            if (PathsEqual(source, target))
            {
                outcome.Errors.Add(name + ": the drawing is already in that Kosha folder.");
                return;
            }
            if (File.Exists(target))
            {
                outcome.Errors.Add(name + ": a drawing already exists in " + folder + ".");
                return;
            }
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [model.Path] = modelTargetPath };
            try
            {
                string dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                bool copied = refHost != null ? refHost.CopyDocument(source, target, map) : CopyFile(source, target);
                if (!copied || !File.Exists(target))
                {
                    outcome.Errors.Add(name + " could not be copied.");
                    return;
                }
                LocalFiles.SetReadOnly(target, false);
            }
            catch (IOException ex) { outcome.Errors.Add(name + ": " + ex.Message); return; }
            catch (UnauthorizedAccessException ex) { outcome.Errors.Add(name + ": " + ex.Message); return; }
            catch (Exception ex) { outcome.Errors.Add(name + ": " + ex.Message); return; }
            var drawing = new CadDocument(source, name, CadDocumentKind.Drawing, null);
            var item = await CopyTreeOneAsync(drawing, target, folder, name, partNumber, description, false, opts, outcome);
            if (item != null)
            {
                item.IsDrawing = true;
                outcome.Copied.Add(item);
            }
        }

        static bool CopyFile(string source, string target)
        {
            File.Copy(source, target, false);
            return File.Exists(target);
        }

        // ----------------------------------------------------- rename or move
        /// <summary>
        /// Renames and/or moves a checked-in file in Kosha and in the workspace, optionally changing its part
        /// number, and repoints every parent assembly that Kosha reports (BOM where-used) at the new file.
        /// </summary>
        public async Task<RenameOrMoveOutcome> RenameOrMoveAsync(DocumentState st, string newKoshaFolder,
                                                                  string newFileName, string newPartNumber, string reason)
        {
            if (st == null || st.Document == null || st.Status == null || !st.Status.Exists)
                throw new KoshaException("Only a file that is in Kosha can be renamed or moved. Check it in first.",
                                         0, "not_in_kosha");
            var doc = st.Document;
            string oldPath = doc.Path;
            string requestedFolder = string.IsNullOrWhiteSpace(newKoshaFolder) ? "" : NormalizeKoshaFolder(newKoshaFolder);
            string previewFolder = requestedFolder.Length > 0 ? requestedFolder : st.Folder;
            string previewName = string.IsNullOrWhiteSpace(newFileName) ? doc.FileName : newFileName.Trim();
            string previewTarget = settings.LocalPathFor(previewFolder, previewName);
            if (!string.IsNullOrEmpty(previewTarget) && !PathsEqual(oldPath, previewTarget) && File.Exists(previewTarget))
                throw new KoshaException(previewName + " already exists locally at " + previewTarget + ". Choose another name or folder.",
                                         0, "local_exists");

            var relocated = await api.RelocateAsync(new RelocateRequest
            {
                DocumentId = st.Status.Id,
                NewFolder = requestedFolder,
                NewFileName = (newFileName ?? "").Trim(),
                NewPartNumber = (newPartNumber ?? "").Trim(),
                Reason = reason ?? "",
            });
            if (relocated == null)
                throw new KoshaException("Kosha sent no answer, so nothing was moved.", 0, "no_answer");

            string responseName = string.IsNullOrEmpty(relocated.FileName) ? doc.FileName : relocated.FileName;
            string responseFolder = !string.IsNullOrEmpty(relocated.Folder) ? relocated.Folder
                : requestedFolder.Length > 0 ? requestedFolder : st.Folder;
            string targetPath = settings.LocalPathFor(responseFolder, responseName);
            if (string.IsNullOrEmpty(targetPath))
                throw new KoshaException("Kosha could not work out where " + responseName +
                                         " belongs: the workspace folder is not set.", 0, "workspace");

            var outcome = new RenameOrMoveOutcome
            {
                DocumentId = relocated.Id, OldPath = oldPath, NewPath = targetPath, FileName = responseName,
                Folder = responseFolder, PartNumber = relocated.PartNumber ?? "",
            };
            bool wasReadOnly = File.Exists(oldPath) && LocalFiles.IsReadOnly(oldPath);
            string partNumber = (newPartNumber ?? "").Trim().ToUpperInvariant();
            if (partNumber.Length > 0)
            {
                try
                {
                    if (wasReadOnly) LocalFiles.SetReadOnly(oldPath, false);
                    host.WriteProperty(doc, "PartNo", partNumber);
                    host.WriteProperty(doc, "Number", partNumber);
                    if (host.HasUnsavedChanges(doc) && !host.Save(doc))
                        outcome.Skipped.Add("The new part number could not be saved into the CAD file.");
                    if (wasReadOnly && PathsEqual(oldPath, targetPath)) LocalFiles.SetReadOnly(oldPath, true);
                }
                catch (Exception ex)
                {
                    outcome.Skipped.Add("The new part number could not be written into the CAD file: " + ex.Message);
                }
            }

            if (!PathsEqual(oldPath, targetPath))
            {
                try
                {
                    if (!File.Exists(oldPath))
                    {
                        outcome.Skipped.Add(doc.FileName + " is not on this PC, so only Kosha was updated.");
                    }
                    else
                    {
                        LocalFiles.SetReadOnly(oldPath, false);
                        string dir = Path.GetDirectoryName(targetPath);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        var workspaceHost = host as ICadHostWorkspace;
                        bool moved = false;
                        if (workspaceHost != null)
                        {
                            try { moved = workspaceHost.SaveAs(doc, targetPath) && File.Exists(targetPath); }
                            catch (Exception) { moved = false; }
                        }
                        if (!moved) File.Move(oldPath, targetPath);
                        if (File.Exists(oldPath) && !PathsEqual(oldPath, targetPath))
                        {
                            LocalFiles.SetReadOnly(oldPath, false);
                            File.Delete(oldPath);
                        }
                        LocalFiles.SetReadOnly(targetPath, wasReadOnly);
                    }
                }
                catch (IOException ex)
                {
                    outcome.Errors.Add("Kosha was updated, but the local copy could not be moved: " + ex.Message);
                }
                catch (UnauthorizedAccessException ex)
                {
                    outcome.Errors.Add("Kosha was updated, but the local copy could not be moved: " + ex.Message);
                }
            }

            var parents = relocated.WhereUsed ?? new List<WhereUsedDocument>();
            if (!PathsEqual(oldPath, targetPath) && parents.Count > 0)
            {
                var refHost = host as ICadHostReferences;
                if (refHost == null)
                {
                    outcome.Skipped.Add("This CAD program cannot update assembly references automatically. Open the " +
                                        "parent assemblies and replace their reference to " + responseName + ".");
                }
                else
                {
                    foreach (var parent in parents)
                    {
                        if (parent == null || string.IsNullOrEmpty(parent.FileName)) continue;
                        string parentFolder = string.IsNullOrEmpty(parent.Folder) ? st.Folder : parent.Folder;
                        string parentPath = settings.LocalPathFor(parentFolder, parent.FileName);
                        if (string.IsNullOrEmpty(parentPath) || !File.Exists(parentPath))
                        {
                            outcome.Skipped.Add(parent.FileName + " is not in your workspace, so its reference was not updated.");
                            continue;
                        }
                        bool parentReadOnly = LocalFiles.IsReadOnly(parentPath);
                        try
                        {
                            if (parentReadOnly) LocalFiles.SetReadOnly(parentPath, false);
                            if (refHost.ReplaceReference(parentPath, oldPath, targetPath))
                                outcome.UpdatedReferences.Add(parent.FileName);
                            else
                                outcome.Errors.Add("The reference in " + parent.FileName + " could not be updated.");
                        }
                        catch (Exception ex)
                        {
                            outcome.Errors.Add("The reference in " + parent.FileName + " could not be updated: " + ex.Message);
                        }
                        finally
                        {
                            if (parentReadOnly) LocalFiles.SetReadOnly(parentPath, true);
                        }
                    }
                }
            }
            return outcome;
        }

        // ---------------------------------------------------------- bulk create/upload
        /// <summary>
        /// Numbers (when needed) and checks in a local assembly and its parts deepest first, into
        /// <see cref="BulkUploadOptions.TargetKoshaFolder"/> for files outside the workspace. Kosha creates the
        /// items and the multi-level BOM from the structure sent with each assembly check-in.
        /// </summary>
        public async Task<BulkUploadOutcome> BulkCreateAndUploadAssemblyAsync(CadDocument doc, BulkUploadOptions opts)
        {
            var outcome = new BulkUploadOutcome();
            if (doc == null) { outcome.Errors.Add("No document is open."); return outcome; }
            opts = opts ?? new BulkUploadOptions();
            string targetFolder = NormalizeKoshaFolder(opts.TargetKoshaFolder);
            var workspaceHost = host as ICadHostWorkspace;
            var seenDrawings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var d in TreeDocuments(doc))
            {
                bool isRoot = SamePath(d, doc);
                var over = FindOverride(opts.Overrides, d.Path, d.FileName);
                if (over != null && over.Skip) { outcome.Skipped.Add(d.FileName + " (skipped)"); continue; }
                try
                {
                    var props = CopyProperties(host.ReadProperties(d));
                    string pn = over != null && !string.IsNullOrWhiteSpace(over.PartNumber)
                        ? over.PartNumber.Trim().ToUpperInvariant()
                        : PartNumbers.PartNumberOf(props, d.Path);
                    if (over != null && !string.IsNullOrWhiteSpace(over.PartNumber))
                    {
                        host.WriteProperty(d, "PartNo", pn);
                        if (HasProperty(props, "Number")) host.WriteProperty(d, "Number", pn);
                    }
                    else if (string.IsNullOrWhiteSpace(pn) && opts.AutoNumberMissing)
                    {
                        pn = (await api.NextPartNumberAsync(opts.PartNumberPrefix ?? "") ?? "").Trim().ToUpperInvariant();
                        if (pn.Length > 0)
                        {
                            // both names: "Number" matches the server's write-back map, "PartNo" is read first
                            host.WriteProperty(d, "Number", pn);
                            host.WriteProperty(d, "PartNo", pn);
                        }
                    }
                    if (over != null && !string.IsNullOrWhiteSpace(over.Description))
                        host.WriteProperty(d, "Description", over.Description.Trim());
                    if (!string.IsNullOrWhiteSpace(opts.ProjectCode))
                        host.WriteProperty(d, "Project", opts.ProjectCode.Trim());

                    string natural = settings.KoshaFolderFor(d.Path);
                    bool inWorkspace = natural != null;
                    string folder = over != null && !string.IsNullOrWhiteSpace(over.TargetFolder)
                        ? NormalizeKoshaFolder(over.TargetFolder)
                        : inWorkspace ? natural : targetFolder;

                    CadDocument upload = d;
                    if (opts.MoveIntoWorkspace && !inWorkspace && workspaceHost != null)
                    {
                        string localDest = settings.LocalPathFor(folder, d.FileName);
                        if (string.IsNullOrEmpty(localDest))
                        {
                            outcome.Errors.Add(d.FileName + ": the workspace folder is not set.");
                            continue;
                        }
                        string dir = Path.GetDirectoryName(localDest);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        if (!workspaceHost.SaveAs(d, localDest))
                        {
                            outcome.Errors.Add(d.FileName + " could not be saved into the workspace.");
                            continue;
                        }
                        upload = new CadDocument(localDest, d.Title, d.Kind, d.Native);
                    }
                    if (host.HasUnsavedChanges(upload) && !host.Save(upload))
                    {
                        outcome.Errors.Add(d.FileName + " could not be saved.");
                        continue;
                    }
                    var result = await CheckInOneAsync(upload, folder, opts.Comment ?? "",
                                                       isActive: isRoot, keep: isRoot && opts.KeepCheckedOut);
                    if (result == null)
                    {
                        outcome.Errors.Add(d.FileName + ": Kosha sent no answer.");
                        continue;
                    }
                    outcome.CheckedIn.Add(new BulkUploadItem
                    {
                        FileName = string.IsNullOrEmpty(result.FileName) ? d.FileName : result.FileName,
                        PartNumber = pn,
                        Folder = folder,
                        DocId = result.Id,
                    });

                    if (opts.IncludeDrawings && d.Kind != CadDocumentKind.Drawing)
                    {
                        string drwPath = FindSiblingDrawing(d.Path);
                        if (!string.IsNullOrEmpty(drwPath) && seenDrawings.Add(drwPath))
                        {
                            string desc3d = over != null && !string.IsNullOrWhiteSpace(over.Description)
                                ? over.Description.Trim()
                                : PartNumbers.DescriptionOf(props, d.Path);
                            await CheckInSiblingDrawingAsync(drwPath, folder, pn, desc3d, opts, outcome);
                        }
                    }
                }
                catch (KoshaException ex) { outcome.Errors.Add(d.FileName + ": " + ex.Message); }
                catch (IOException ex) { outcome.Errors.Add(d.FileName + ": " + ex.Message); }
                catch (UnauthorizedAccessException ex) { outcome.Errors.Add(d.FileName + ": " + ex.Message); }
            }
            return outcome;
        }

        async Task CheckInSiblingDrawingAsync(string drwPath, string folder, string partNumber, string fallbackDescription,
                                              BulkUploadOptions opts, BulkUploadOutcome outcome)
        {
            string drwName = Path.GetFileName(drwPath);
            try
            {
                string localPath = drwPath;
                if (opts.MoveIntoWorkspace && settings.KoshaFolderFor(drwPath) == null)
                {
                    string dest = settings.LocalPathFor(folder, drwName);
                    if (!string.IsNullOrEmpty(dest))
                    {
                        string dir = Path.GetDirectoryName(dest);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        if (!string.Equals(drwPath, dest, StringComparison.OrdinalIgnoreCase))
                            File.Copy(drwPath, dest, overwrite: true);
                        localPath = dest;
                    }
                }

                CadDocument opened = null;
                try { opened = host.Open(localPath, CadDocumentKind.Drawing); }
                catch (Exception) { opened = null; }

                try
                {
                    var drwProps = new Dictionary<string, string>();
                    if (opened != null)
                    {
                        var raw = host.ReadProperties(opened) ?? new Dictionary<string, string>();
                        foreach (var kv in raw)
                            if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                                drwProps[kv.Key] = kv.Value.Trim();
                    }
                    if (!string.IsNullOrWhiteSpace(partNumber))
                        drwProps["part_number"] = partNumber;
                    if (!HasProperty(drwProps, "description") && !string.IsNullOrWhiteSpace(fallbackDescription))
                        drwProps["description"] = fallbackDescription;
                    if (!string.IsNullOrWhiteSpace(opts.ProjectCode) && !HasProperty(drwProps, "Project"))
                        drwProps["Project"] = opts.ProjectCode.Trim();

                    var pdfHost = host as ICadHostPdf;
                    byte[] fileBytes = opened != null ? host.ReadFileBytes(opened) : File.ReadAllBytes(localPath);
                    byte[] previewPng = opened != null ? host.ExportPreviewPng(opened) : null;
                    byte[] drawingPdf = opened != null && pdfHost != null ? pdfHost.ExportDrawingPdf(opened) : null;

                    var req = new CheckinRequest
                    {
                        Folder = folder,
                        FileName = drwName,
                        File = fileBytes,
                        Properties = drwProps,
                        PreviewPng = previewPng,
                        DrawingPdf = drawingPdf,
                        Comment = opts.Comment ?? "",
                        KeepCheckedOut = false,
                        Source = host.ProgramName,
                    };
                    var drwResult = await api.CheckInAsync(req);
                    if (drwResult != null)
                    {
                        LocalFiles.SetReadOnly(localPath, true);
                        outcome.CheckedIn.Add(new BulkUploadItem
                        {
                            FileName = string.IsNullOrEmpty(drwResult.FileName) ? drwName : drwResult.FileName,
                            PartNumber = partNumber,
                            Folder = folder,
                            DocId = drwResult.Id,
                        });
                    }
                }
                finally
                {
                    if (opened != null)
                    {
                        try { host.Close(opened); } catch (Exception) { }
                    }
                }
            }
            catch (KoshaException ex) { outcome.Errors.Add(drwName + ": " + ex.Message); }
            catch (IOException ex) { outcome.Errors.Add(drwName + ": " + ex.Message); }
            catch (UnauthorizedAccessException ex) { outcome.Errors.Add(drwName + ": " + ex.Message); }
        }

        static readonly string[] SiblingDrawingExtensions = { ".slddrw", ".drw", ".dwg", ".dxf" };

        static string FindSiblingDrawing(string modelPath)
        {
            if (string.IsNullOrWhiteSpace(modelPath)) return null;
            string dir = Path.GetDirectoryName(modelPath);
            string stem = Path.GetFileNameWithoutExtension(modelPath);
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(stem) || !Directory.Exists(dir)) return null;
            try
            {
                var files = Directory.GetFiles(dir);
                foreach (var ext in SiblingDrawingExtensions)
                {
                    string wanted = stem + ext;
                    foreach (var f in files)
                        if (string.Equals(Path.GetFileName(f), wanted, StringComparison.OrdinalIgnoreCase))
                            return f;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }

        /// <summary>Saves the open document through the CAD program into the local folder that mirrors Kosha's folder.</summary>
        public Task<string> SaveActiveToKoshaFolderAsync(string koshaFolder, string fileName = null)
        {
            var doc = host.ActiveDocument;
            var workspaceHost = host as ICadHostWorkspace;
            if (doc == null || workspaceHost == null) return Task.FromResult<string>(null);
            string target = settings.LocalPathFor(NormalizeKoshaFolder(koshaFolder),
                                                  string.IsNullOrWhiteSpace(fileName) ? doc.FileName : fileName);
            if (string.IsNullOrEmpty(target)) return Task.FromResult<string>(null);
            string dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            return Task.FromResult(workspaceHost.SaveAs(doc, target) ? target : null);
        }

        /// <summary>
        /// Brings a file from Kosha to its local place, verified against the fingerprint, and then opens it or
        /// inserts it into the active assembly. The existing local copy, when it differs, is kept in
        /// <see cref="KeepFolder"/> before it is replaced.
        /// </summary>
        public async Task<string> OpenOrInsertFromKoshaAsync(int docId, string koshaFolder, string fileName, string expectedSha,
                                                             CadDocumentKind kind, bool insertIntoAssembly)
        {
            string localPath = settings.LocalPathFor(koshaFolder, fileName);
            if (string.IsNullOrEmpty(localPath))
                throw new KoshaException("Kosha cannot work out where to put " + (fileName ?? "this file") +
                                         ": the workspace folder is not set.", 0, "workspace");
            bool differs = !File.Exists(localPath);
            if (!differs && !string.IsNullOrEmpty(expectedSha))
            {
                try { differs = !string.Equals(KoshaApiClient.Sha256File(localPath), expectedSha, StringComparison.OrdinalIgnoreCase); }
                catch (IOException) { differs = true; }
                catch (UnauthorizedAccessException) { differs = true; }
            }
            if (differs)
            {
                byte[] bytes = await api.DownloadAsync(docId, expectedSha);
                string dir = Path.GetDirectoryName(localPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                LocalFiles.ReplaceKeepingOld(localPath, bytes, KeepFolder);
            }
            LocalFiles.SetReadOnly(localPath, true);
            var workspaceHost = host as ICadHostWorkspace;
            if (insertIntoAssembly && workspaceHost != null)
            {
                if (!workspaceHost.InsertComponent(localPath))
                    throw new KoshaException(host.ProgramName + " could not insert " + fileName + ".", 0, "insert_failed");
            }
            else
            {
                host.Open(localPath, kind);
            }
            return localPath;
        }

        // ------------------------------------------------------------------ helpers
        static Dictionary<string, string> CopyProperties(IDictionary<string, string> props)
        {
            var copy = new Dictionary<string, string>();
            if (props != null)
                foreach (var kv in props)
                    if (!string.IsNullOrEmpty(kv.Key)) copy[kv.Key] = kv.Value ?? "";
            return copy;
        }

        void ApplyWriteback(CadDocument doc, Dictionary<string, string> writeback)
        {
            foreach (var kv in writeback)
                if (!string.IsNullOrEmpty(kv.Key)) host.WriteProperty(doc, kv.Key, kv.Value ?? "");
        }

        static string NormalizeKoshaFolder(string folder)
        {
            var parts = new List<string>();
            foreach (var segment in (folder ?? "").Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string part = segment.Trim();
                if (part.Length == 0 || part == "." || part == "..") continue;
                if (parts.Count == 0 && string.Equals(part, "Kosha", StringComparison.OrdinalIgnoreCase)) continue;
                parts.Add(part);
            }
            return parts.Count == 0 ? "Kosha" : "Kosha/" + string.Join("/", parts);
        }

        List<CadDocument> TreeDocuments(CadDocument doc)
        {
            var docs = new List<CadDocument>();
            if (doc == null) return docs;
            var references = host.ReferencedDocumentsDeepestFirst(doc);
            if (references != null)
                foreach (var r in references)
                    if (r != null && !SamePath(r, doc) && !docs.Any(x => SamePath(x, r))) docs.Add(r);
            docs.Add(doc);   // the open document is always last: children are handled before their parent
            return docs;
        }

        static bool SamePath(CadDocument a, CadDocument b) =>
            a != null && b != null && string.Equals(a.Path ?? "", b.Path ?? "", StringComparison.OrdinalIgnoreCase);

        static bool PathsEqual(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
            catch (Exception) { return false; }
        }

        /// <summary>Selected paths as a set; both the full path and the file name are accepted, ignoring case.</summary>
        static HashSet<string> SelectionSet(IEnumerable<string> selectedPaths)
        {
            if (selectedPaths == null) return null;
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in selectedPaths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string path = raw.Trim();
                set.Add(path);
                set.Add(path.Replace('\\', '/'));
                string name = Path.GetFileName(path);
                if (!string.IsNullOrEmpty(name)) set.Add(name);
            }
            return set;
        }

        static bool IsSelected(CadDocument doc, HashSet<string> selected)
        {
            if (selected == null) return true;
            string path = doc.Path ?? "";
            return selected.Contains(path) || selected.Contains(path.Replace('\\', '/')) ||
                   (!string.IsNullOrEmpty(doc.FileName) && selected.Contains(doc.FileName));
        }

        static CopyTreeItemOverride FindCopyOverride(Dictionary<string, CopyTreeItemOverride> overrides, string path,
                                                       string fileName)
        {
            if (overrides == null) return null;
            CopyTreeItemOverride found;
            if (!string.IsNullOrEmpty(path) && overrides.TryGetValue(path, out found) && found != null) return found;
            if (!string.IsNullOrEmpty(fileName) && overrides.TryGetValue(fileName, out found) && found != null) return found;
            foreach (var kv in overrides)
            {
                if (kv.Value == null) continue;
                if (string.Equals(kv.Key, path, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(kv.Key ?? ""), fileName, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
            return null;
        }

        static BulkItemOverride FindOverride(Dictionary<string, BulkItemOverride> overrides, string path, string fileName)
        {
            if (overrides == null) return null;
            BulkItemOverride found;
            if (!string.IsNullOrEmpty(path) && overrides.TryGetValue(path, out found) && found != null) return found;
            if (!string.IsNullOrEmpty(fileName) && overrides.TryGetValue(fileName, out found) && found != null) return found;
            foreach (var kv in overrides)
            {
                if (kv.Value == null) continue;
                if (string.Equals(kv.Key, path, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(kv.Key ?? ""), fileName, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
            return null;
        }

        static bool HasProperty(IDictionary<string, string> props, string name)
        {
            if (props != null)
                foreach (var kv in props)
                    if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static StructureLine ToLine(CadComponent c) => new StructureLine
        {
            File = Path.GetFileName(c.Path),
            Configuration = c.Configuration ?? "",
            PartNumber = PartNumbers.PartNumberOf(c.Properties, c.Path),
            Description = PartNumbers.DescriptionOf(c.Properties, c.Path),
            Material = c.Material ?? "",
            Quantity = c.Quantity,
            IsVirtual = c.IsVirtual,
        };
    }
}
