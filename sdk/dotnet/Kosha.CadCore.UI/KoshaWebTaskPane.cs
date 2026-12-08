// SPDX-License-Identifier: Apache-2.0
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Kosha.Client;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Kosha.CadCore.UI
{
    /// <summary>
    /// Modern Task Pane embedding the Kosha web client (#/addin?pane=1) inside Edge WebView2,
    /// bridged to the local CAD host via <c>window.koshaHost</c>. Falls back cleanly to
    /// <see cref="KoshaTaskPane"/> if WebView2 Runtime is unavailable.
    /// </summary>
    public sealed class KoshaWebTaskPane : UserControl, IUserPrompts
    {
        readonly ICadHost host;
        readonly ITokenProtector protector;
        readonly string settingsFile;
        readonly KoshaSettings settings;
        readonly KoshaApiClient api;
        readonly CadSession session;

        readonly Panel topBar = new Panel { Dock = DockStyle.Top, Height = 30, Padding = new Padding(4, 3, 4, 3) };
        readonly Label statusLbl = new Label { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        readonly Button reloadBtn = new Button { Text = "Reload", Dock = DockStyle.Right, Width = 58 };
        readonly Button cfgBtn = new Button { Text = "Server…", Dock = DockStyle.Right, Width = 64 };
        readonly WebView2 webView = new WebView2 { Dock = DockStyle.Fill };

        bool webReady;
        bool initialized;
        KoshaTaskPane fallbackPane;

        public KoshaWebTaskPane(ICadHost host, string settingsFile = null, ITokenProtector protector = null)
        {
            this.host = host ?? throw new ArgumentNullException(nameof(host));
            this.protector = protector ?? TokenProtectors.ForThisMachine();
            this.settingsFile = settingsFile ?? Path.Combine(KoshaSettings.DefaultFolder, "settings.json");
            settings = KoshaSettings.Load(this.settingsFile, this.protector);
            api = new KoshaApiClient(settings);
            session = new CadSession(host, api, settings, this);

            Font = new Font("Segoe UI", 8.5f);
            BackColor = host.Theme == CadTheme.Dark ? Color.FromArgb(37, 41, 46) : Color.White;
            ForeColor = host.Theme == CadTheme.Dark ? Color.FromArgb(232, 234, 237) : Color.FromArgb(22, 25, 29);

            statusLbl.Text = "Kosha · " + (string.IsNullOrWhiteSpace(settings.ServerUrl) ? "Not configured" : settings.ServerUrl);
            reloadBtn.Click += (s, e) => NavigateToAddin();
            cfgBtn.Click += (s, e) => OpenConnectionDialog();

            topBar.Controls.Add(statusLbl);
            topBar.Controls.Add(reloadBtn);
            topBar.Controls.Add(cfgBtn);

            Controls.Add(webView);
            Controls.Add(topBar);
            HandleCreated += (s, e) => { if (!initialized) _ = InitWebViewAsync(); };
        }

        public CadSession Session => session;

        public bool Confirm(string title, string message) =>
            MessageBox.Show(this, message, title, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;

        public void RefreshStatus()
        {
            if (fallbackPane != null)
            {
                fallbackPane.RefreshStatus();
                return;
            }
            if (!webReady || webView.CoreWebView2 == null) return;
            try
            {
                _ = PushEventAsync("activeDocChanged", null);
            }
            catch (Exception) { }
        }

        async Task InitWebViewAsync()
        {
            initialized = true;
            try
            {
                string userData = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Kosha", "WebView2");
                Directory.CreateDirectory(userData);
                var env = await CoreWebView2Environment.CreateAsync(null, userData);
                await webView.EnsureCoreWebView2Async(env);

                var core = webView.CoreWebView2;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = true;
                core.Settings.AreDevToolsEnabled = true;

                await core.AddScriptToExecuteOnDocumentCreatedAsync(BuildHostShimScript());
                core.WebMessageReceived += OnWebMessageReceived;
                webReady = true;
                NavigateToAddin();
            }
            catch (Exception ex)
            {
                SwitchToFallback("WebView2 unavailable (" + ex.Message + "). Using classic pane.");
            }
        }

        void SwitchToFallback(string note)
        {
            if (fallbackPane != null) return;
            try
            {
                Controls.Remove(webView);
                Controls.Remove(topBar);
                fallbackPane = new KoshaTaskPane(host, settingsFile, protector) { Dock = DockStyle.Fill };
                Controls.Add(fallbackPane);
                fallbackPane.RefreshStatus();
            }
            catch (Exception)
            {
                MessageBox.Show(this, note, "Kosha", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        void NavigateToAddin()
        {
            if (!webReady || webView.CoreWebView2 == null) return;
            string baseUrl = (settings.ServerUrl ?? "").Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(baseUrl))
            {
                OpenConnectionDialog();
                return;
            }
            statusLbl.Text = "Kosha · " + baseUrl;
            try
            {
                webView.CoreWebView2.Navigate(baseUrl + "/#/addin?pane=1");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Cannot open " + baseUrl + ": " + ex.Message, "Kosha", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        void OpenConnectionDialog()
        {
            using (var f = new Form
            {
                Text = "Kosha connection",
                Width = 380,
                Height = 205,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false,
                MaximizeBox = false,
            })
            {
                var l1 = new Label { Text = "Kosha server URL", Left = 12, Top = 12, Width = 340 };
                var tbUrl = new TextBox { Text = settings.ServerUrl ?? "http://localhost:8080", Left = 12, Top = 32, Width = 340 };
                var l2 = new Label { Text = "Local workspace folder", Left = 12, Top = 64, Width = 340 };
                var tbWs = new TextBox { Text = settings.WorkspaceRoot ?? @"C:\Kosha", Left = 12, Top = 84, Width = 266 };
                var browse = new Button { Text = "Browse…", Left = 284, Top = 83, Width = 68 };
                browse.Click += (s, e) =>
                {
                    using (var dlg = new FolderBrowserDialog { SelectedPath = tbWs.Text })
                        if (dlg.ShowDialog(f) == DialogResult.OK) tbWs.Text = dlg.SelectedPath;
                };
                var ok = new Button { Text = "Save & Connect", Left = 232, Top = 124, Width = 120, DialogResult = DialogResult.OK };
                var cancel = new Button { Text = "Cancel", Left = 144, Top = 124, Width = 80, DialogResult = DialogResult.Cancel };
                f.Controls.AddRange(new Control[] { l1, tbUrl, l2, tbWs, browse, cancel, ok });
                f.AcceptButton = ok;
                f.CancelButton = cancel;
                if (f.ShowDialog(this) != DialogResult.OK) return;
                settings.ServerUrl = tbUrl.Text.Trim();
                settings.WorkspaceRoot = tbWs.Text.Trim();
                SaveSettings();
                NavigateToAddin();
            }
        }

        void SaveSettings()
        {
            try { settings.Save(protector); }
            catch (Exception) { }
        }

        string BuildHostShimScript()
        {
            string progJson = JsonConvert.SerializeObject(host.ProgramName ?? "CAD");
            return @"
(function() {
  if (window.koshaHost && window.koshaHost.isCadPane) return;
  var seq = 1;
  var pending = {};
  var listeners = [];
  window.__koshaHostReply = function(id, ok, payload) {
    var p = pending[id];
    if (!p) return;
    delete pending[id];
    if (ok) p.resolve(payload);
    else p.reject(new Error(typeof payload === 'string' ? payload : (payload && payload.message) || 'CAD host error'));
  };
  window.__koshaHostEvent = function(type, payload) {
    for (var i = 0; i < listeners.length; i++) {
      try { listeners[i](type, payload); } catch (e) {}
    }
  };
  window.koshaHost = {
    isCadPane: true,
    programName: " + progJson + @",
    call: function(method, params) {
      return new Promise(function(resolve, reject) {
        var id = seq++;
        pending[id] = { resolve: resolve, reject: reject };
        window.chrome.webview.postMessage({ id: id, method: method, params: params || {} });
      });
    },
    onEvent: function(fn) {
      if (typeof fn === 'function') listeners.push(fn);
      return function() {
        var idx = listeners.indexOf(fn);
        if (idx >= 0) listeners.splice(idx, 1);
      };
    }
  };
})();";
        }

        async Task PushEventAsync(string type, object payload)
        {
            if (!webReady || webView.CoreWebView2 == null) return;
            string js = "window.__koshaHostEvent && window.__koshaHostEvent(" +
                        JsonConvert.SerializeObject(type) + "," + JsonConvert.SerializeObject(payload) + ");";
            await webView.CoreWebView2.ExecuteScriptAsync(js);
        }

        async Task ReplyAsync(int id, bool ok, object payload)
        {
            if (!webReady || webView.CoreWebView2 == null) return;
            string js = "window.__koshaHostReply && window.__koshaHostReply(" +
                        id + "," + (ok ? "true" : "false") + "," + JsonConvert.SerializeObject(payload) + ");";
            await webView.CoreWebView2.ExecuteScriptAsync(js);
        }

        async void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            int id = 0;
            try
            {
                var msg = JObject.Parse(e.WebMessageAsJson);
                id = msg.Value<int>("id");
                string method = msg.Value<string>("method") ?? "";
                var p = msg["params"] as JObject ?? new JObject();
                object result = await DispatchAsync(method, p);
                await ReplyAsync(id, true, result);
            }
            catch (Exception ex)
            {
                try { await ReplyAsync(id, false, ex.Message); }
                catch (Exception) { }
            }
        }

        async Task<object> DispatchAsync(string method, JObject p)
        {
            switch (method)
            {
                case "syncAuth":
                    if (!string.IsNullOrWhiteSpace(p.Value<string>("serverUrl")))
                        settings.ServerUrl = p.Value<string>("serverUrl").Trim();
                    if (!string.IsNullOrWhiteSpace(p.Value<string>("token")))
                        settings.Token = p.Value<string>("token").Trim();
                    if (!string.IsNullOrWhiteSpace(p.Value<string>("username")))
                        settings.Username = p.Value<string>("username").Trim();
                    if (p["workspaceRoot"] != null && !string.IsNullOrWhiteSpace(p.Value<string>("workspaceRoot")))
                        settings.WorkspaceRoot = p.Value<string>("workspaceRoot").Trim();
                    SaveSettings();
                    statusLbl.Text = "Kosha · " + settings.ServerUrl;
                    return new
                    {
                        serverUrl = settings.ServerUrl,
                        workspaceRoot = settings.WorkspaceRoot,
                        username = settings.Username,
                        programName = host.ProgramName,
                    };

                case "pickWorkspaceFolder":
                    using (var dlg = new FolderBrowserDialog { SelectedPath = settings.WorkspaceRoot ?? "" })
                    {
                        if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                        {
                            settings.WorkspaceRoot = dlg.SelectedPath;
                            SaveSettings();
                        }
                    }
                    return new { workspaceRoot = settings.WorkspaceRoot };

                case "getState":
                    return await BuildStatePayloadAsync();

                case "inspectAssembly":
                    return await BuildAssemblyPayloadAsync();

                case "nextNumber":
                {
                    var doc = host.ActiveDocument;
                    string prefix = p.Value<string>("prefix") ?? settings.PartNumberPrefix ?? "";
                    string pn = await session.NextNumberAsync(doc, prefix);
                    if (doc != null && !string.IsNullOrEmpty(pn))
                        host.WriteProperty(doc, "Number", pn);
                    SaveSettings();
                    return new { partNumber = pn };
                }

                case "saveProperties":
                {
                    var doc = host.ActiveDocument ?? throw new InvalidOperationException("No active CAD document.");
                    var dict = p["properties"]?.ToObject<Dictionary<string, string>>() ?? new Dictionary<string, string>();
                    await session.SavePropertiesAsync(doc, dict);
                    return new { ok = true };
                }

                case "syncWriteback":
                {
                    var doc = host.ActiveDocument ?? throw new InvalidOperationException("No active CAD document.");
                    int docId = p.Value<int>("documentId");
                    var written = await session.SyncWritebackPropertiesAsync(doc, docId);
                    return new { properties = written };
                }

                case "checkIn":
                {
                    var doc = host.ActiveDocument ?? throw new InvalidOperationException("No active CAD document.");
                    var st = await session.DescribeAsync(doc);
                    string pn = p.Value<string>("partNumber") ?? "";
                    string desc = p.Value<string>("description") ?? "";
                    string comment = p.Value<string>("comment") ?? "";
                    bool keep = p.Value<bool?>("keepCheckedOut") ?? false;
                    bool withComps = p.Value<bool?>("withComponents") ?? true;
                    string overrideFolder = p.Value<string>("overrideFolder");
                    var selected = p["selectedPaths"]?.ToObject<List<string>>();
                    CheckinOutcome res = (!string.IsNullOrWhiteSpace(overrideFolder) || selected != null)
                        ? await session.CheckInTreeAsync(st, pn, desc, comment, keep,
                            withComps ? selected : (IEnumerable<string>)Array.Empty<string>(), overrideFolder)
                        : await session.CheckInAsync(st, pn, desc, comment, keep, withComps);
                    return new
                    {
                        summary = res.Summary(),
                        docId = res.Result?.Id ?? 0,
                        alsoCheckedIn = res.AlsoCheckedIn,
                        skipped = res.Skipped,
                        writeback = res.Writeback,
                    };
                }

                case "checkOut":
                {
                    var doc = host.ActiveDocument ?? throw new InvalidOperationException("No active CAD document.");
                    bool includeChildren = p.Value<bool?>("includeChildren") ?? false;
                    var selected = p["selectedPaths"]?.ToObject<List<string>>();
                    if (!includeChildren && selected == null)
                    {
                        var st = await session.DescribeAsync(doc);
                        await session.CheckOutAsync(st);
                        return new { succeeded = new[] { doc.FileName }, skipped = Array.Empty<string>(), errors = Array.Empty<string>(), summary = "Checked out " + doc.FileName };
                    }
                    var r = await session.CheckOutTreeAsync(doc, selected);
                    return new { succeeded = r.Succeeded, skipped = r.Skipped, errors = r.Errors, summary = r.Summary() };
                }

                case "undoCheckOut":
                {
                    var doc = host.ActiveDocument ?? throw new InvalidOperationException("No active CAD document.");
                    bool includeChildren = p.Value<bool?>("includeChildren") ?? false;
                    var selected = p["selectedPaths"]?.ToObject<List<string>>();
                    if (!includeChildren && selected == null)
                    {
                        var st = await session.DescribeAsync(doc);
                        await session.UndoCheckOutAsync(st);
                        return new { succeeded = new[] { doc.FileName }, skipped = Array.Empty<string>(), errors = Array.Empty<string>(), summary = "Unlocked " + doc.FileName };
                    }
                    var r = await session.UndoCheckOutTreeAsync(doc, selected);
                    return new { succeeded = r.Succeeded, skipped = r.Skipped, errors = r.Errors, summary = r.Summary() };
                }

                case "getLatest":
                {
                    var doc = host.ActiveDocument ?? throw new InvalidOperationException("No active CAD document.");
                    bool includeChildren = p.Value<bool?>("includeChildren") ?? false;
                    var selected = p["selectedPaths"]?.ToObject<List<string>>();
                    if (!includeChildren && selected == null)
                    {
                        var st = await session.DescribeAsync(doc);
                        string kept = await session.GetLatestAsync(st);
                        return new { succeeded = new[] { doc.FileName }, skipped = Array.Empty<string>(), errors = Array.Empty<string>(), summary = string.IsNullOrEmpty(kept) ? "Up to date" : "Updated " + doc.FileName };
                    }
                    var r = await session.GetLatestTreeAsync(doc, selected);
                    return new { succeeded = r.Succeeded, skipped = r.Skipped, errors = r.Errors, summary = r.Summary() };
                }

                case "bulkUploadAssembly":
                {
                    var doc = host.ActiveDocument ?? throw new InvalidOperationException("Open an assembly or part in " + host.ProgramName + " first.");
                    var opts = new BulkUploadOptions
                    {
                        TargetKoshaFolder = p.Value<string>("targetKoshaFolder") ?? "Kosha",
                        PartNumberPrefix = p.Value<string>("partNumberPrefix") ?? "",
                        AutoNumberMissing = p.Value<bool?>("autoNumberMissing") ?? true,
                        MoveIntoWorkspace = p.Value<bool?>("moveIntoWorkspace") ?? false,
                        ProjectCode = p.Value<string>("projectCode") ?? "",
                        Comment = p.Value<string>("comment") ?? "",
                        KeepCheckedOut = p.Value<bool?>("keepCheckedOut") ?? false,
                    };
                    if (p["overrides"] is JObject ovObj)
                    {
                        foreach (var prop in ovObj.Properties())
                        {
                            var o = prop.Value as JObject;
                            if (o == null) continue;
                            opts.Overrides[prop.Name] = new BulkItemOverride
                            {
                                Skip = o.Value<bool?>("skip") ?? false,
                                PartNumber = o.Value<string>("partNumber") ?? "",
                                Description = o.Value<string>("description") ?? "",
                                TargetFolder = o.Value<string>("targetFolder") ?? "",
                            };
                        }
                    }
                    var res = await session.BulkCreateAndUploadAssemblyAsync(doc, opts);
                    return new
                    {
                        summary = res.Summary(),
                        ok = res.Ok,
                        checkedIn = res.CheckedIn.Select(x => new { fileName = x.FileName, partNumber = x.PartNumber, folder = x.Folder, docId = x.DocId }).ToList(),
                        skipped = res.Skipped,
                        errors = res.Errors,
                    };
                }

                case "saveActiveToFolder":
                {
                    string folder = p.Value<string>("koshaFolder") ?? "";
                    string fileName = p.Value<string>("fileName");
                    string savedPath = await session.SaveActiveToKoshaFolderAsync(folder, fileName);
                    return new { path = savedPath, koshaFolder = folder };
                }

                case "openFromKosha":
                {
                    int docId = p.Value<int>("documentId");
                    string folder = p.Value<string>("koshaFolder") ?? "Kosha";
                    string fileName = p.Value<string>("fileName") ?? "";
                    string sha = p.Value<string>("expectedSha") ?? "";
                    bool insert = p.Value<bool?>("insert") ?? false;
                    var kind = KindFromFileName(fileName, p.Value<string>("kind"));
                    string localPath = await session.OpenOrInsertFromKoshaAsync(docId, folder, fileName, sha, kind, insert);
                    return new { localPath, action = insert ? "inserted" : "opened" };
                }

                default:
                    throw new InvalidOperationException("Unknown CAD host method: " + method);
            }
        }

        async Task<object> BuildStatePayloadAsync()
        {
            var doc = host.ActiveDocument;
            var st = await session.DescribeAsync(doc);
            var activeObj = doc == null ? null : new
            {
                title = st.Title,
                path = doc.Path,
                filePath = doc.Path,
                filename = doc.FileName,
                fileName = doc.FileName,
                kind = doc.Kind.ToString().ToLowerInvariant(),
                isSaved = doc.IsSaved,
                folder = st.Folder,
                koshaFolder = st.Folder,
                inWorkspace = !string.IsNullOrEmpty(st.Folder),
                insideWorkspace = !string.IsNullOrEmpty(st.Folder),
                partNumber = st.PartNumber,
                description = st.Description,
                material = st.Material,
                properties = st.Properties ?? new Dictionary<string, string>(),
                message = st.Message,
                status = st.Message,
                warning = st.Warning,
                existsInKosha = st.IsInKosha,
                inKosha = st.IsInKosha,
                docId = st.Status?.Id ?? 0,
                documentId = st.Status?.Id ?? 0,
                revision = st.Status?.Revision ?? "",
                state = st.Status?.State ?? "",
                stateLabel = st.Status?.StateLabel ?? "",
                version = st.Status?.Version ?? 0,
                checkedOut = st.CheckedOutToMe,
                checkedOutToMe = st.CheckedOutToMe,
                checkedOutByMe = st.CheckedOutToMe,
                checkedOutBy = st.Status?.CheckedOutName ?? "",
                checkedOutByName = st.Status?.CheckedOutName ?? "",
                canCheckOut = st.CanCheckOut,
                canCheckIn = st.CanCheckIn,
                canUndo = st.CanUndo,
                canGetLatest = st.CanGetLatest,
                offersComponents = st.OffersComponents,
                hasUnsavedChanges = host.HasUnsavedChanges(doc),
            };
            return new
            {
                programName = host.ProgramName,
                workspaceRoot = settings.WorkspaceRoot,
                activeDocument = activeObj,
                active = activeObj,
            };
        }

        async Task<object> BuildAssemblyPayloadAsync()
        {
            var doc = host.ActiveDocument;
            if (doc == null) return new { rootFileName = "", nodes = Array.Empty<object>() };
            var nodes = await session.InspectAssemblyTreeAsync(doc);
            return new
            {
                rootFileName = doc.FileName,
                nodes = nodes.Select(n => new
                {
                    path = n.Path,
                    filePath = n.Path,
                    filename = n.FileName,
                    fileName = n.FileName,
                    kind = n.Kind.ToString().ToLowerInvariant(),
                    isRoot = n.IsRoot,
                    koshaFolder = n.KoshaFolder,
                    inWorkspace = n.InWorkspace,
                    partNumber = n.PartNumber,
                    description = n.Description,
                    material = n.Material,
                    properties = n.Properties ?? new Dictionary<string, string>(),
                    existsInKosha = n.ExistsInKosha,
                    inKosha = n.ExistsInKosha,
                    docId = n.DocId,
                    documentId = n.DocId,
                    revision = n.Revision,
                    state = n.State,
                    stateLabel = n.StateLabel,
                    checkedOut = n.CheckedOutToMe,
                    checkedOutToMe = n.CheckedOutToMe,
                    checkedOutByMe = n.CheckedOutToMe,
                    checkedOutBy = n.CheckedOutByName,
                    checkedOutByName = n.CheckedOutByName,
                    canCheckOut = n.CanCheckOut,
                    canCheckIn = n.CanCheckIn,
                    canUndo = n.CanUndo,
                    canGetLatest = n.CanGetLatest,
                    hasUnsavedChanges = n.HasUnsavedChanges,
                }).ToList(),
            };
        }

        static CadDocumentKind KindFromFileName(string fileName, string kindHint)
        {
            if (string.Equals(kindHint, "assembly", StringComparison.OrdinalIgnoreCase)) return CadDocumentKind.Assembly;
            if (string.Equals(kindHint, "drawing", StringComparison.OrdinalIgnoreCase)) return CadDocumentKind.Drawing;
            if (string.Equals(kindHint, "part", StringComparison.OrdinalIgnoreCase)) return CadDocumentKind.Part;
            string ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();
            if (ext == ".sldasm") return CadDocumentKind.Assembly;
            if (ext == ".slddrw" || ext == ".dwg" || ext == ".dxf") return CadDocumentKind.Drawing;
            return CadDocumentKind.Part;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                webView.Dispose();
                fallbackPane?.Dispose();
                api.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
