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

    /// <summary>Everything the Task Pane sends for "+ New from template".</summary>
    public sealed class NewFromTemplateRequest
    {
        /// <summary>Kosha document id of the template; 0 starts from the CAD program's own default template.</summary>
        public int TemplateDocId { get; set; }
        /// <summary>Kosha folder the template lives in; the local copy is kept in the workspace's Templates folder.</summary>
        public string TemplateFolder { get; set; } = "";
        public string TemplateFileName { get; set; } = "";
        /// <summary>Fingerprint of the template document, checked after the download.</summary>
        public string TemplateSha { get; set; } = "";
        public CadDocumentKind Kind { get; set; } = CadDocumentKind.Part;
        /// <summary>Kosha folder the new file belongs to, e.g. "Projects/PRJ-26-001/MEC".</summary>
        public string TargetKoshaFolder { get; set; } = "Kosha";
        /// <summary>Blank asks the server for the next number in the prefix's series.</summary>
        public string PartNumber { get; set; } = "";
        public string Prefix { get; set; } = "";
        public string Description { get; set; } = "";
        public string ProjectCode { get; set; } = "";
        /// <summary>Check the new file in at once, kept checked out so the engineer can start modelling.</summary>
        public bool CheckInImmediately { get; set; } = true;
    }

    public sealed class NewFromTemplateOutcome
    {
        public string LocalPath { get; set; } = "";
        public string PartNumber { get; set; } = "";
        public string Folder { get; set; } = "";
        public int DocId { get; set; }
    }

    /// <summary>What a library sync did, file by file, so the pane can explain every skipped one.</summary>
    public sealed class LibrarySyncOutcome
    {
        public List<string> Downloaded { get; } = new List<string>();
        public List<string> UpToDate { get; } = new List<string>();
        public List<string> Skipped { get; } = new List<string>();
        public List<string> Errors { get; } = new List<string>();
        public bool Ok => Errors.Count == 0;

        public string Summary()
        {
            string text = string.Format(CultureInfo.InvariantCulture, "Library sync: {0} downloaded, {1} up to date.",
                Downloaded.Count, UpToDate.Count);
            if (Skipped.Count > 0) text += Environment.NewLine + "Skipped: " + string.Join(", ", Skipped);
            if (Errors.Count > 0) text += Environment.NewLine + "Errors: " + string.Join(", ", Errors);
            return text;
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

        // ------------------------------------------------------- new from template
        /// <summary>
        /// Starts a new part, assembly or drawing from a Kosha template (or the CAD program's own default one),
        /// numbers it, writes its properties, saves it where the chosen Kosha folder mirrors into the workspace and,
        /// when asked, checks it in while keeping it checked out so the engineer can start modelling.
        /// </summary>
        public async Task<NewFromTemplateOutcome> CreateFromTemplateAsync(NewFromTemplateRequest req)
        {
            if (req == null) throw new ArgumentNullException(nameof(req));
            var templateHost = host as ICadHostTemplates;
            if (templateHost == null)
                throw new KoshaException(host.ProgramName + " cannot start a document from a template.", 0, "unsupported");
            var workspaceHost = host as ICadHostWorkspace;
            if (workspaceHost == null)
                throw new KoshaException(host.ProgramName + " cannot save a document into the Kosha workspace.", 0, "unsupported");
            if (string.IsNullOrEmpty(settings.WorkspaceRoot))
                throw new KoshaException("Set your Kosha workspace folder first, so the new file has somewhere to go.",
                                         0, "workspace");

            string folder = NormalizeKoshaFolder(req.TargetKoshaFolder);
            string partNumber = (req.PartNumber ?? "").Trim();
            string prefix = !string.IsNullOrWhiteSpace(req.Prefix) ? req.Prefix.Trim() : (settings.PartNumberPrefix ?? "").Trim();
            if (partNumber.Length == 0 && prefix.Length > 0)
                partNumber = (await api.NextPartNumberAsync(prefix) ?? "").Trim();

            string localTemplate = null;
            if (req.TemplateDocId > 0)
            {
                string templateName = Path.GetFileName(req.TemplateFileName ?? "");
                if (string.IsNullOrEmpty(templateName))
                    templateName = "template" + ExtensionFor(req.Kind).ToLowerInvariant();
                string tplFolder = string.IsNullOrWhiteSpace(req.TemplateFolder) ? "Templates" : req.TemplateFolder;
                localTemplate = settings.LocalPathFor(tplFolder, templateName);
                if (string.IsNullOrEmpty(localTemplate))
                    localTemplate = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                                 "Kosha", "Templates", templateName);
                byte[] bytes = await api.DownloadAsync(req.TemplateDocId, req.TemplateSha);   // verified before anything is touched
                string templateDir = Path.GetDirectoryName(localTemplate);
                if (!string.IsNullOrEmpty(templateDir)) Directory.CreateDirectory(templateDir);
                LocalFiles.ReplaceKeepingOld(localTemplate, bytes, KeepFolder);
            }

            var document = templateHost.NewFromTemplate(localTemplate, req.Kind);
            if (document == null)
                throw new KoshaException(host.ProgramName + " could not start a new " +
                                         req.Kind.ToString().ToLowerInvariant() + ".", 0, "new_failed");

            if (partNumber.Length > 0)
            {
                host.WriteProperty(document, "Number", partNumber);
                host.WriteProperty(document, "PartNo", partNumber);
            }
            if (!string.IsNullOrWhiteSpace(req.Description)) host.WriteProperty(document, "Description", req.Description.Trim());
            if (!string.IsNullOrWhiteSpace(req.ProjectCode)) host.WriteProperty(document, "Project", req.ProjectCode.Trim());
            if (!string.IsNullOrWhiteSpace(settings.Username)) host.WriteProperty(document, "DrawnBy", settings.Username.Trim());

            string stem = partNumber;
            if (stem.Length == 0 && !string.IsNullOrWhiteSpace(req.TemplateFileName))
                stem = Path.GetFileNameWithoutExtension(req.TemplateFileName);
            if (string.IsNullOrWhiteSpace(stem)) stem = req.Kind.ToString();
            string fileName = SafeFileName(stem) + ExtensionFor(req.Kind);
            string targetPath = settings.LocalPathFor(folder, fileName);
            if (string.IsNullOrEmpty(targetPath))
                throw new KoshaException("Kosha cannot work out where to save " + fileName +
                                         ": the workspace folder is not set.", 0, "workspace");
            string dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (!workspaceHost.SaveAs(document, targetPath))
                throw new KoshaException(host.ProgramName + " could not save " + fileName + ".", 0, "save_failed");

            var saved = new CadDocument(targetPath, fileName, req.Kind, document.Native);
            int docId = 0;
            if (req.CheckInImmediately)
            {
                var result = await CheckInOneAsync(saved, folder, "Created from template.", isActive: true, keep: true);
                docId = result?.Id ?? 0;
                if (host.HasUnsavedChanges(saved)) host.Save(saved);
            }
            return new NewFromTemplateOutcome
            {
                LocalPath = targetPath, PartNumber = partNumber, Folder = folder, DocId = docId,
            };
        }

        static string ExtensionFor(CadDocumentKind kind) =>
            kind == CadDocumentKind.Assembly ? ".SLDASM" : kind == CadDocumentKind.Drawing ? ".SLDDRW" : ".SLDPRT";

        static string SafeFileName(string stem)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) stem = stem.Replace(c, '-');
            stem = stem.Trim().TrimEnd('.');
            return stem.Length == 0 ? "New" : stem;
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

        // ------------------------------------------------------------- library sync
        /// <summary>
        /// Mirrors a Kosha folder (the standard-parts library by default) into the workspace read-only: missing and
        /// changed files are downloaded and verified, files already matching stay as they are, and every file is
        /// locked read-only so a standard part cannot drift on one workstation. Old local copies are kept.
        /// </summary>
        public async Task<LibrarySyncOutcome> SyncLibraryFolderAsync(string koshaFolder = "Library", bool releasedOnly = false)
        {
            var outcome = new LibrarySyncOutcome();
            string folder = string.IsNullOrWhiteSpace(koshaFolder) ? "Library" : koshaFolder.Trim();
            var manifest = await api.GetFolderManifestAsync(folder, releasedOnly);
            if (manifest == null || !manifest.Exists)
            {
                outcome.Errors.Add("The Kosha folder " + folder + " does not exist, so nothing was synced.");
                return outcome;
            }
            foreach (var file in manifest.Files ?? new List<FolderManifestFile>())
            {
                if (file == null || string.IsNullOrWhiteSpace(file.FileName)) continue;
                string localPath = settings.LocalPathFor(file.FolderPath, file.FileName);
                if (string.IsNullOrEmpty(localPath))
                {
                    outcome.Skipped.Add(file.FileName + " (the workspace folder is not set)");
                    continue;
                }
                try
                {
                    if (LocalFileDiffers(localPath, file.LatestSha))
                    {
                        byte[] bytes = await api.DownloadAsync(file.Id, file.LatestSha);   // verified before anything is touched
                        string dir = Path.GetDirectoryName(localPath);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        LocalFiles.ReplaceKeepingOld(localPath, bytes, KeepFolder);
                        outcome.Downloaded.Add(file.FileName);
                    }
                    else
                    {
                        outcome.UpToDate.Add(file.FileName);
                    }
                    LocalFiles.SetReadOnly(localPath, true);
                }
                catch (KoshaException ex) { outcome.Errors.Add(file.FileName + ": " + ex.Message); }
                catch (IOException ex) { outcome.Errors.Add(file.FileName + ": " + ex.Message); }
                catch (UnauthorizedAccessException ex) { outcome.Errors.Add(file.FileName + ": " + ex.Message); }
            }
            return outcome;
        }

        static bool LocalFileDiffers(string path, string expectedSha)
        {
            if (!File.Exists(path)) return true;
            if (string.IsNullOrEmpty(expectedSha)) return false;
            try { return !string.Equals(KoshaApiClient.Sha256File(path), expectedSha, StringComparison.OrdinalIgnoreCase); }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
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
