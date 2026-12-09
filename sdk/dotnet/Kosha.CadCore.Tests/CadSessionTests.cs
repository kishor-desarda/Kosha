// SPDX-License-Identifier: Apache-2.0
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Kosha.Client;
using NUnit.Framework;

namespace Kosha.CadCore.Tests
{
    public class CadSessionTests
    {
        string root;
        FakeCadHost host;
        FakeKoshaServer server;
        KoshaSettings settings;
        YesPrompts prompts;
        CadSession session;

        [SetUp]
        public async Task SetUp()
        {
            root = Path.Combine(Path.GetTempPath(), "kosha-cad-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            host = new FakeCadHost();
            server = new FakeKoshaServer();
            settings = KoshaSettings.Load(Path.Combine(root, "settings.json"), new MemoryOnlyTokenProtector());
            settings.ServerUrl = "http://kosha.test";
            settings.WorkspaceRoot = Path.Combine(root, "ws");
            prompts = new YesPrompts();
            session = new CadSession(host, new KoshaApiClient(settings, server), settings, prompts) { KeepFolder = Path.Combine(root, "kept") };
            await session.SignInAsync("asha", "right");
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(root, true);
        }

        string Ws(params string[] parts) => Path.Combine(new[] { settings.WorkspaceRoot }.Concat(parts).ToArray());

        [Test]
        public async Task NewPart_CanBeCheckedIn_WithPropertiesAndSimilarWarning()
        {
            var doc = host.Add(Ws("Products", "Mixers", "MX-100-020 Agitator Shaft.sldprt"), CadDocumentKind.Part,
                props: new Dictionary<string, string> { ["Material"] = "42CrMo4", ["Finish"] = "Painted" });
            var st = await session.DescribeAsync(doc);
            Assert.That(st.Folder, Is.EqualTo("Kosha/Products/Mixers"));
            Assert.That(st.PartNumber, Is.EqualTo("MX-100-020"));
            Assert.That(st.Description, Is.EqualTo("Agitator Shaft"));
            Assert.That(st.IsInKosha, Is.False);
            Assert.That(st.CanCheckIn, Is.True);
            Assert.That(st.Warning, Does.Contain("STD-BH-2208"));

            var outcome = await session.CheckInAsync(st, "", "", "First issue", keepCheckedOut: false, withComponents: true);
            var saved = server.Find("Kosha/Products/Mixers", "MX-100-020 Agitator Shaft.sldprt");
            Assert.That(saved, Is.Not.Null);
            Assert.That((string)saved.Props["part_number"], Is.EqualTo("MX-100-020"));
            Assert.That((string)saved.Props["material"], Is.EqualTo("42CrMo4"));
            Assert.That((string)saved.Props["finish"], Is.EqualTo("Painted"));
            Assert.That((string)saved.Props["weight"], Is.EqualTo("1.5"));
            Assert.That(saved.Source, Is.EqualTo("FakeCAD 1.0"));
            Assert.That(LocalFiles.IsReadOnly(doc.Path), Is.True, "checked-in files are read-only until checked out");
            Assert.That(outcome.Summary(), Does.Contain("version 1 of revision A"));
        }

        [Test]
        public async Task CheckOut_Edit_CheckIn_RaisesVersion()
        {
            var doc = host.Add(Ws("Products", "MX-100-030 Housing.sldprt"), CadDocumentKind.Part);
            await session.CheckInAsync(await session.DescribeAsync(doc), "", "", "", false, false);

            var st = await session.DescribeAsync(doc);
            Assert.That(st.CanCheckOut && !st.CanCheckIn, Is.True);
            await session.CheckOutAsync(st);
            Assert.That(LocalFiles.IsReadOnly(doc.Path), Is.False);

            File.WriteAllText(doc.Path, "edited");
            st = await session.DescribeAsync(doc);
            Assert.That(st.CheckedOutToMe && st.CanCheckIn && st.CanUndo, Is.True);
            var outcome = await session.CheckInAsync(st, "mx-100-030", "Bearing housing", "Wider base", false, false);
            Assert.That(outcome.Result.Version, Is.EqualTo(2));
            Assert.That(host.Props[doc.Path]["PartNo"], Is.EqualTo("MX-100-030"), "part number written back upper-case");
            Assert.That(host.Log, Does.Contain("save MX-100-030 Housing.sldprt"), "unsaved changes are saved before check-in");
        }

        [Test]
        public async Task Assembly_ChecksInNewComponentsFirst_AndSendsStructure()
        {
            var a = host.Add(Ws("Products", "MX-100-010 Disc.sldprt"), CadDocumentKind.Part);
            var b = host.Add(Ws("Products", "MX-100-011 Hub.sldprt"), CadDocumentKind.Part);
            var outside = host.Add(Path.Combine(root, "elsewhere", "Bolt.sldprt"), CadDocumentKind.Part);
            var asm = host.Add(Ws("Products", "MX-100-000 Agitator.sldasm"), CadDocumentKind.Assembly);
            host.References[asm.Path] = new List<CadDocument> { a, b, outside };

            var outcome = await session.CheckInAsync(await session.DescribeAsync(asm), "", "", "", false, withComponents: true);
            Assert.That(outcome.AlsoCheckedIn, Is.EquivalentTo(new[] { "MX-100-010 Disc.sldprt", "MX-100-011 Hub.sldprt" }));
            Assert.That(outcome.Skipped.Single(), Does.Contain("Bolt.sldprt"));
            var order = server.Docs.Select(d => d.FileName).ToList();
            Assert.That(order.Last(), Is.EqualTo("MX-100-000 Agitator.sldasm"), "components before the assembly");
            var structure = server.Find("Kosha/Products", "MX-100-000 Agitator.sldasm").Structure;
            Assert.That(structure.Count(), Is.EqualTo(3));
            Assert.That((int)structure[0]["qty"], Is.EqualTo(2));
            Assert.That(outcome.Summary(), Does.Contain("engineering BOM"));

            // second time: components already in Kosha and not checked out are left alone
            var asmState = await session.DescribeAsync(asm);
            await session.CheckOutAsync(asmState);
            var again = await session.CheckInAsync(await session.DescribeAsync(asm), "", "", "", false, true);
            Assert.That(again.AlsoCheckedIn, Is.Empty);
        }

        [Test]
        public async Task GetLatest_KeepsTheOldLocalFile_AndVerifiesTheDownload()
        {
            var doc = host.Add(Ws("Products", "MX-200-001 Flange.dwg"), CadDocumentKind.Drawing, "version one");
            await session.CheckInAsync(await session.DescribeAsync(doc), "", "", "", false, false);
            server.Docs[0].Content = System.Text.Encoding.UTF8.GetBytes("version two");   // someone else checked in

            File.SetAttributes(doc.Path, FileAttributes.Normal);
            File.WriteAllText(doc.Path, "my local experiment");
            var st = await session.DescribeAsync(doc);
            Assert.That(st.Warning, Does.Contain("different from the latest version"));
            string kept = await session.GetLatestAsync(st);

            Assert.That(File.ReadAllText(doc.Path), Is.EqualTo("version two"));
            Assert.That(File.ReadAllText(kept), Is.EqualTo("my local experiment"), "nothing is lost");
            Assert.That(host.Log, Is.EqualTo(new[] { "close MX-200-001 Flange.dwg", "open MX-200-001 Flange.dwg" }));
        }

        [Test]
        public async Task Declining_GetLatest_ChangesNothing()
        {
            var doc = host.Add(Ws("Products", "MX-200-002 Plate.dwg"), CadDocumentKind.Drawing, "mine");
            await session.CheckInAsync(await session.DescribeAsync(doc), "", "", "", false, false);
            prompts.Answer = false;
            Assert.That(await session.GetLatestAsync(await session.DescribeAsync(doc)), Is.EqualTo(""));
            Assert.That(File.ReadAllText(doc.Path), Is.EqualTo("mine"));
        }

        [Test]
        public async Task FilesOutsideTheWorkspace_AreExplained()
        {
            var doc = host.Add(Path.Combine(root, "Desktop", "X.sldprt"), CadDocumentKind.Part);
            var st = await session.DescribeAsync(doc);
            Assert.That(st.Message, Does.Contain("outside your Kosha workspace"));
            Assert.That(st.CanCheckIn || st.CanCheckOut, Is.False);
            Assert.That((await session.DescribeAsync(new CadDocument("", "Part1", CadDocumentKind.Part, null))).Message, Does.Contain("Save the document"));
            Assert.That((await session.DescribeAsync(null)).Message, Does.Contain("Open a part"));
        }

        [Test]
        public async Task SomeoneElsesCheckOut_IsShownWithTheReason()
        {
            var doc = host.Add(Ws("Products", "MX-300-001 Belt.sldprt"), CadDocumentKind.Part);
            await session.CheckInAsync(await session.DescribeAsync(doc), "", "", "", false, false);
            server.Docs[0].CheckedOutBy = 99;
            var st = await session.DescribeAsync(doc);
            Assert.That(st.Message, Does.Contain("Checked out by Daniel Okafor"));
            Assert.That(st.CanCheckOut || st.CanCheckIn, Is.False);
            Assert.That(st.Warning, Is.EqualTo("Checked out by someone else."));
        }

        [Test]
        public void ServerErrors_BecomePlainMessages()
        {
            var bad = new CadSession(host, new KoshaApiClient(settings, server), settings, prompts);
            var ex = Assert.ThrowsAsync<KoshaException>(() => bad.SignInAsync("asha", "wrong"));
            Assert.That(ex.Message, Is.EqualTo("Wrong user name or password."));
            server.Offline = true;
            ex = Assert.ThrowsAsync<KoshaException>(() => session.DescribeAsync(host.Add(Ws("P", "A-1 X.sldprt"), CadDocumentKind.Part)));
            Assert.That(ex.IsNetwork && ex.Message.Contains("Cannot reach the Kosha server"), Is.True);
        }

        [Test]
        public async Task NextNumber_IsWrittenToTheDocument()
        {
            var doc = host.Add(Ws("Products", "New part.sldprt"), CadDocumentKind.Part);
            Assert.That(await session.NextNumberAsync(doc, "MX-100-"), Is.EqualTo("MX-100-001"));
            Assert.That(host.Props[doc.Path]["PartNo"], Is.EqualTo("MX-100-001"));
            Assert.That(settings.PartNumberPrefix, Is.EqualTo("MX-100-"));
        }

        [Test]
        public async Task CheckIn_SendsEveryCustomProperty_WithItsOriginalName()
        {
            var custom = new Dictionary<string, string>
            {
                ["Description_EN"] = "Agitator shaft",
                ["PartType"] = "Manufactured",
                ["UnitOfMeasure"] = "EA",
                ["NCAGE"] = "U1234",
                ["NSN"] = "3040-00-123-4567",
                ["MTBF_h"] = "12000",
                ["LRCS_Include"] = "Yes",
                ["LRCS_Max"] = "9",
                ["Project"] = "PRJ-26-001",
                ["Material"] = "42CrMo4",
                ["Finish"] = "Painted",
            };
            var doc = host.Add(Ws("Products", "Mixers", "MX-100-020 Agitator Shaft.sldprt"), CadDocumentKind.Part, props: custom);

            var st = await session.DescribeAsync(doc);
            Assert.That(st.Properties, Is.EquivalentTo(custom), "the pane sees every property of the open document");

            await session.CheckInAsync(st, "", "", "First issue", keepCheckedOut: false, withComponents: false);
            var saved = server.Find("Kosha/Products/Mixers", "MX-100-020 Agitator Shaft.sldprt");
            Assert.That(saved, Is.Not.Null);
            foreach (var kv in custom)
                Assert.That((string)saved.Props[kv.Key], Is.EqualTo(kv.Value), kv.Key);
            Assert.That((string)saved.Props["part_number"], Is.EqualTo("MX-100-020"));
            Assert.That((string)saved.Props["description"], Is.EqualTo("Agitator Shaft"));
            Assert.That((string)saved.Props["material"], Is.EqualTo("42CrMo4"));
            Assert.That((string)saved.Props["weight"], Is.EqualTo("1.5"));
            Assert.That((string)saved.Props["finish"], Is.EqualTo("Painted"), "the lower-case alias is still sent");
        }

        [Test]
        public async Task SaveProperties_WritesAndSavesTheDocument()
        {
            var doc = host.Add(Ws("Products", "MX-100-040 Cover.sldprt"), CadDocumentKind.Part);
            await session.SavePropertiesAsync(doc, new Dictionary<string, string> { ["NCAGE"] = "U9999", ["NSN"] = "1234-56-789" });
            Assert.That(host.Props[doc.Path]["NCAGE"], Is.EqualTo("U9999"));
            Assert.That(host.Props[doc.Path]["NSN"], Is.EqualTo("1234-56-789"));
            Assert.That(host.Log, Does.Contain("save MX-100-040 Cover.sldprt"));
        }

        [Test]
        public async Task Writeback_IsAppliedOnlyWhileTheFileStaysCheckedOut()
        {
            server.ServerWriteback["Number"] = "MX-999-001";
            server.ServerWriteback["Revision"] = "B";
            server.ServerWriteback["CheckedBy"] = "Asha Menon";

            var kept = host.Add(Ws("Products", "MX-900-001 Kept.sldprt"), CadDocumentKind.Part);
            var outcome = await session.CheckInAsync(await session.DescribeAsync(kept), "", "", "", keepCheckedOut: true, withComponents: false);
            Assert.That(outcome.Writeback["Number"], Is.EqualTo("MX-999-001"), "the screen can show what Kosha asked for");
            Assert.That(host.Props[kept.Path]["Number"], Is.EqualTo("MX-999-001"));
            Assert.That(host.Props[kept.Path]["Revision"], Is.EqualTo("B"));

            var checkedIn = host.Add(Ws("Products", "MX-900-002 Read only.sldprt"), CadDocumentKind.Part);
            await session.CheckInAsync(await session.DescribeAsync(checkedIn), "", "", "", keepCheckedOut: false, withComponents: false);
            Assert.That(host.Props[checkedIn.Path].ContainsKey("Number"), Is.False,
                "a checked-in file is read-only; writing to it would break its fingerprint");

            // the explicit sync also leaves a read-only file alone ...
            int docId = server.Find("Kosha/Products", "MX-900-002 Read only.sldprt").Id;
            var synced = await session.SyncWritebackPropertiesAsync(checkedIn, docId);
            Assert.That(synced["CheckedBy"], Is.EqualTo("Asha Menon"));
            Assert.That(host.Props[checkedIn.Path].ContainsKey("CheckedBy"), Is.False);

            // ... and fills it after the designer checks it out
            await session.CheckOutAsync(await session.DescribeAsync(checkedIn));
            await session.SyncWritebackPropertiesAsync(checkedIn, docId);
            Assert.That(host.Props[checkedIn.Path]["CheckedBy"], Is.EqualTo("Asha Menon"));
        }

        [Test]
        public async Task InspectAssemblyTree_ListsPartsDeepestFirst_WithPropertiesAndKoshaStatus()
        {
            var part = host.Add(Ws("Products", "P-1 Shaft.sldprt"), CadDocumentKind.Part,
                props: new Dictionary<string, string>
                {
                    ["PartNo"] = "P-1", ["Description"] = "Shaft", ["Description_EN"] = "Welle", ["Material"] = "Steel",
                });
            var sub = host.Add(Ws("Products", "P-2 Gearbox.sldasm"), CadDocumentKind.Assembly);
            var root = host.Add(Ws("Products", "P-3 Mixer.sldasm"), CadDocumentKind.Assembly);
            host.References[sub.Path] = new List<CadDocument> { part };
            host.References[root.Path] = new List<CadDocument> { part, sub };

            await session.CheckInAsync(await session.DescribeAsync(part), "", "", "", false, false);
            await session.CheckInAsync(await session.DescribeAsync(sub), "", "", "", false, false);
            await session.CheckInAsync(await session.DescribeAsync(root), "", "", "", false, false);

            var nodes = await session.InspectAssemblyTreeAsync(root);
            Assert.That(nodes.Select(n => n.FileName), Is.EqualTo(new[] { "P-1 Shaft.sldprt", "P-2 Gearbox.sldasm", "P-3 Mixer.sldasm" }));

            var p = nodes[0];
            Assert.That(p.IsRoot, Is.False);
            Assert.That(p.Kind, Is.EqualTo(CadDocumentKind.Part));
            Assert.That(p.InWorkspace, Is.True);
            Assert.That(p.KoshaFolder, Is.EqualTo("Kosha/Products"));
            Assert.That(p.PartNumber, Is.EqualTo("P-1"));
            Assert.That(p.Description, Is.EqualTo("Shaft"));
            Assert.That(p.Material, Is.EqualTo("Steel"));
            Assert.That(p.Properties["Description_EN"], Is.EqualTo("Welle"));
            Assert.That(p.ExistsInKosha, Is.True);
            Assert.That(p.DocId, Is.GreaterThan(0));
            Assert.That(p.Revision, Is.EqualTo("A"));
            Assert.That(p.CanCheckOut, Is.True);
            Assert.That(p.CanCheckIn, Is.False);
            Assert.That(p.HasUnsavedChanges, Is.False);

            var r = nodes[2];
            Assert.That(r.IsRoot, Is.True);
            Assert.That(r.Kind, Is.EqualTo(CadDocumentKind.Assembly));
            Assert.That(r.CanGetLatest, Is.True);
        }

        [Test]
        public async Task CheckOutAndUndoTree_CoverSubassemblyAndParts_AndHonourTheSelection()
        {
            var p1 = host.Add(Ws("Products", "MX-1 Bracket.sldprt"), CadDocumentKind.Part);
            var p2 = host.Add(Ws("Products", "MX-2 Plate.sldprt"), CadDocumentKind.Part);
            var sub = host.Add(Ws("Products", "MX-3 Frame.sldasm"), CadDocumentKind.Assembly);
            var root = host.Add(Ws("Products", "MX-4 Machine.sldasm"), CadDocumentKind.Assembly);
            host.References[sub.Path] = new List<CadDocument> { p1, p2 };
            host.References[root.Path] = new List<CadDocument> { p1, p2, sub };
            foreach (var d in new[] { p1, p2, sub, root })
                await session.CheckInAsync(await session.DescribeAsync(d), "", "", "", false, false);

            var done = await session.CheckOutTreeAsync(root);
            Assert.That(done.Errors, Is.Empty);
            Assert.That(done.Succeeded, Is.EqualTo(new[] { p1.FileName, p2.FileName, sub.FileName, root.FileName }));
            foreach (var d in new[] { p1, p2, sub, root })
                Assert.That(LocalFiles.IsReadOnly(d.Path), Is.False, d.FileName + " is editable after the tree check-out");
            Assert.That(server.Docs.All(d => d.CheckedOutBy == server.UserId), Is.True);

            var undone = await session.UndoCheckOutTreeAsync(root);
            Assert.That(undone.Errors, Is.Empty);
            Assert.That(undone.Succeeded.Count, Is.EqualTo(4));
            foreach (var d in new[] { p1, p2, sub, root })
                Assert.That(LocalFiles.IsReadOnly(d.Path), Is.True, d.FileName + " is read-only again");
            Assert.That(server.Docs.All(d => d.CheckedOutBy == null), Is.True);

            var one = await session.CheckOutTreeAsync(root, new[] { p1.Path });
            Assert.That(one.Succeeded, Is.EqualTo(new[] { p1.FileName }));
            Assert.That(server.Find("Kosha/Products", p1.FileName).CheckedOutBy, Is.EqualTo(server.UserId));
            Assert.That(server.Find("Kosha/Products", p2.FileName).CheckedOutBy, Is.Null);
            Assert.That(server.Find("Kosha/Products", root.FileName).CheckedOutBy, Is.Null);
        }

        [Test]
        public async Task BulkCreateAndUpload_NumbersEveryFile_AndUploadsTheTreeIntoTheChosenFolder()
        {
            var local = Path.Combine(root, "outside", "assembly");
            var p1 = host.Add(Path.Combine(local, "Shaft.sldprt"), CadDocumentKind.Part);
            var p2 = host.Add(Path.Combine(local, "Housing.sldprt"), CadDocumentKind.Part);
            var sub = host.Add(Path.Combine(local, "Gearbox.sldasm"), CadDocumentKind.Assembly);
            var rootAsm = host.Add(Path.Combine(local, "Mixer.sldasm"), CadDocumentKind.Assembly);
            host.References[sub.Path] = new List<CadDocument> { p1, p2 };
            host.References[rootAsm.Path] = new List<CadDocument> { p1, p2, sub };

            var opts = new BulkUploadOptions
            {
                TargetKoshaFolder = "Projects/PRJ-26-001/MEC",   // no "Kosha/" prefix on purpose
                PartNumberPrefix = "PRJ-26-001-MEC-",
                ProjectCode = "PRJ-26-001",
                Comment = "First upload",
                Overrides = new Dictionary<string, BulkItemOverride>(StringComparer.OrdinalIgnoreCase)
                {
                    [p2.Path] = new BulkItemOverride { Description = "Gear housing" },
                },
            };

            var outcome = await session.BulkCreateAndUploadAssemblyAsync(rootAsm, opts);
            Assert.That(outcome.Errors, Is.Empty);
            Assert.That(outcome.CheckedIn.Select(x => x.FileName),
                Is.EqualTo(new[] { "Shaft.sldprt", "Housing.sldprt", "Gearbox.sldasm", "Mixer.sldasm" }), "deepest first, root last");
            Assert.That(server.Calls.Count(c => c == "POST /api/numbering/next"), Is.EqualTo(4));
            Assert.That(server.NumberPrefixes, Is.All.EqualTo("PRJ-26-001-MEC-"));

            foreach (var d in new[] { p1, p2, sub, rootAsm })
            {
                Assert.That(host.Props[d.Path]["PartNo"], Is.Not.Empty, d.FileName + " got a part number property");
                Assert.That(host.Props[d.Path]["Number"], Is.EqualTo(host.Props[d.Path]["PartNo"]));
                Assert.That(host.Props[d.Path]["Project"], Is.EqualTo("PRJ-26-001"), d.FileName + " names its project");
            }
            Assert.That(host.Props[p2.Path]["Description"], Is.EqualTo("Gear housing"));

            Assert.That(server.Docs.Select(d => d.Folder).Distinct().Single(), Is.EqualTo("Kosha/Projects/PRJ-26-001/MEC"));
            foreach (var d in server.Docs)
                Assert.That((string)d.Props["Project"], Is.EqualTo("PRJ-26-001"));
            Assert.That(outcome.CheckedIn.All(x => x.DocId > 0), Is.True);
            Assert.That(outcome.CheckedIn.All(x => x.Folder == "Kosha/Projects/PRJ-26-001/MEC"), Is.True);
            Assert.That(outcome.CheckedIn.Single(x => x.FileName == "Mixer.sldasm").PartNumber, Is.Not.Empty);
            Assert.That(outcome.Summary(), Does.Contain("Checked in 4 file(s)."));

            // the assembly check-in carries the structure with the freshly written child numbers
            var structure = server.Find("Kosha/Projects/PRJ-26-001/MEC", "Mixer.sldasm").Structure;
            Assert.That(structure.Count(), Is.EqualTo(3));
            var shaftLine = structure.First(l => (string)l["file"] == "Shaft.sldprt");
            Assert.That((string)shaftLine["part_number"], Is.EqualTo(host.Props[p1.Path]["PartNo"]));
        }

        [Test]
        public async Task BulkCreateAndUpload_MoveIntoWorkspace_SavesLocalCopiesBeforeUploading()
        {
            var p1 = host.Add(Path.Combine(root, "elsewhere", "Bracket.sldprt"), CadDocumentKind.Part);
            var asm = host.Add(Path.Combine(root, "elsewhere", "Frame.sldasm"), CadDocumentKind.Assembly);
            host.References[asm.Path] = new List<CadDocument> { p1 };

            var opts = new BulkUploadOptions
            {
                TargetKoshaFolder = "Kosha/Products/Frames",
                MoveIntoWorkspace = true,
                ProjectCode = "PRJ-26-002",
            };
            var outcome = await session.BulkCreateAndUploadAssemblyAsync(asm, opts);
            Assert.That(outcome.Errors, Is.Empty);

            string bracket = Ws("Products", "Frames", "Bracket.sldprt");
            string frame = Ws("Products", "Frames", "Frame.sldasm");
            Assert.That(File.Exists(bracket), Is.True);
            Assert.That(File.Exists(frame), Is.True);
            Assert.That(host.Log, Does.Contain("saveas Bracket.sldprt"));
            Assert.That(host.Log, Does.Contain("saveas Frame.sldasm"));
            Assert.That(host.Props[bracket]["PartNo"], Is.Not.Empty);
            Assert.That(host.Props[bracket]["Project"], Is.EqualTo("PRJ-26-002"));
            Assert.That(server.Docs.All(d => d.Folder == "Kosha/Products/Frames"), Is.True);
            Assert.That(server.Docs.Count, Is.EqualTo(2));
        }

        [Test]
        public async Task BulkCreateAndUpload_SkipsFilesThePersonLeftOut()
        {
            var p1 = host.Add(Path.Combine(root, "outside", "Shaft.sldprt"), CadDocumentKind.Part);
            var p2 = host.Add(Path.Combine(root, "outside", "Housing.sldprt"), CadDocumentKind.Part);
            var asm = host.Add(Path.Combine(root, "outside", "Mixer.sldasm"), CadDocumentKind.Assembly);
            host.References[asm.Path] = new List<CadDocument> { p1, p2 };

            var outcome = await session.BulkCreateAndUploadAssemblyAsync(asm, new BulkUploadOptions
            {
                TargetKoshaFolder = "Products/Mixers",
                Overrides = new Dictionary<string, BulkItemOverride>(StringComparer.OrdinalIgnoreCase)
                {
                    [p2.FileName] = new BulkItemOverride { Skip = true },
                },
            });

            Assert.That(outcome.Errors, Is.Empty);
            Assert.That(outcome.Skipped.Single(), Does.Contain("Housing.sldprt"));
            Assert.That(outcome.CheckedIn.Select(x => x.FileName), Is.EqualTo(new[] { "Shaft.sldprt", "Mixer.sldasm" }));
            Assert.That(server.Find("Kosha/Products/Mixers", "Housing.sldprt"), Is.Null);
        }

        [Test]
        public async Task GetLatestTree_ReplacesChangedCopies_AndReopensTheOpenDocument()
        {
            var part = host.Add(Ws("Products", "MX-5 Pin.sldprt"), CadDocumentKind.Part, "old part");
            var asm = host.Add(Ws("Products", "MX-6 Assembly.sldasm"), CadDocumentKind.Assembly, "old asm");
            host.References[asm.Path] = new List<CadDocument> { part };
            await session.CheckInAsync(await session.DescribeAsync(part), "", "", "", false, false);
            await session.CheckInAsync(await session.DescribeAsync(asm), "", "", "", false, false);
            server.Find("Kosha/Products", part.FileName).Content = System.Text.Encoding.UTF8.GetBytes("new part");
            server.Find("Kosha/Products", asm.FileName).Content = System.Text.Encoding.UTF8.GetBytes("new asm");

            File.SetAttributes(part.Path, FileAttributes.Normal);
            File.WriteAllText(part.Path, "my part");
            File.SetAttributes(asm.Path, FileAttributes.Normal);
            File.WriteAllText(asm.Path, "my asm");

            var outcome = await session.GetLatestTreeAsync(asm);
            Assert.That(outcome.Errors, Is.Empty);
            Assert.That(outcome.Succeeded, Is.EquivalentTo(new[] { part.FileName, asm.FileName }));
            Assert.That(File.ReadAllText(part.Path), Is.EqualTo("new part"));
            Assert.That(File.ReadAllText(asm.Path), Is.EqualTo("new asm"));
            Assert.That(LocalFiles.IsReadOnly(part.Path), Is.True);
            Assert.That(host.Log, Does.Contain("close MX-6 Assembly.sldasm"));
            Assert.That(host.Log, Does.Contain("open MX-6 Assembly.sldasm"));
        }

        [Test]
        public async Task CheckInTree_ChecksInTheSelectedChild_AndUsesTheChosenFolder()
        {
            var p1 = host.Add(Path.Combine(root, "outside", "Shaft.sldprt"), CadDocumentKind.Part);
            var p2 = host.Add(Path.Combine(root, "outside", "Housing.sldprt"), CadDocumentKind.Part);
            var asm = host.Add(Ws("Products", "Mixer.sldasm"), CadDocumentKind.Assembly);
            host.References[asm.Path] = new List<CadDocument> { p1, p2 };

            var outcome = await session.CheckInTreeAsync(await session.DescribeAsync(asm), "", "", "Tree", false,
                                                         new[] { p1.Path }, "Projects/PRJ-26-001/MEC");
            Assert.That(outcome.Result.FileName, Is.EqualTo("Mixer.sldasm"));
            Assert.That(outcome.AlsoCheckedIn, Is.EqualTo(new[] { "Shaft.sldprt" }));
            Assert.That(server.Find("Kosha/Projects/PRJ-26-001/MEC", "Mixer.sldasm"), Is.Not.Null);
            Assert.That(server.Find("Kosha/Projects/PRJ-26-001/MEC", "Shaft.sldprt"), Is.Not.Null,
                "a selected child outside the workspace goes to the folder chosen for the tree");
            Assert.That(server.Find("Kosha/Projects/PRJ-26-001/MEC", "Housing.sldprt"), Is.Null);
            Assert.That(server.Find("Kosha/Products", "Mixer.sldasm"), Is.Null, "the chosen folder overrides the workspace folder");
        }

        [Test]
        public async Task SaveActiveToKoshaFolder_SavesThroughTheCadProgram()
        {
            var doc = host.Add(Ws("Products", "Working.sldprt"), CadDocumentKind.Part);
            host.Active = doc;

            string saved = await session.SaveActiveToKoshaFolderAsync("Projects/PRJ-26-001/MEC", "Final part.sldprt");
            Assert.That(saved, Is.EqualTo(Ws("Projects", "PRJ-26-001", "MEC", "Final part.sldprt")));
            Assert.That(File.Exists(saved), Is.True);
            Assert.That(host.Log, Does.Contain("saveas Final part.sldprt"));
        }

        [Test]
        public async Task OpenOrInsertFromKosha_DownloadsAVerifiedCopy_ThenOpensOrInsertsIt()
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes("kosha content");
            string sha = KoshaApiClient.Sha256(bytes);
            server.Docs.Add(new FakeKoshaServer.Doc
            {
                Id = 42, Folder = "Kosha/Products", FileName = "MX-1 Cover.sldprt", Content = bytes,
            });
            string local = Ws("Products", "MX-1 Cover.sldprt");

            string opened = await session.OpenOrInsertFromKoshaAsync(42, "Kosha/Products", "MX-1 Cover.sldprt", sha,
                                                                     CadDocumentKind.Part, insertIntoAssembly: false);
            Assert.That(opened, Is.EqualTo(local));
            Assert.That(File.ReadAllText(local), Is.EqualTo("kosha content"));
            Assert.That(LocalFiles.IsReadOnly(local), Is.True);
            Assert.That(host.Active.Path, Is.EqualTo(local));
            Assert.That(host.Log, Does.Contain("open MX-1 Cover.sldprt"));

            LocalFiles.SetReadOnly(local, false);
            File.WriteAllText(local, "my local changes");
            string inserted = await session.OpenOrInsertFromKoshaAsync(42, "Products", "MX-1 Cover.sldprt", sha,
                                                                       CadDocumentKind.Part, insertIntoAssembly: true);
            Assert.That(inserted, Is.EqualTo(local));
            Assert.That(File.ReadAllText(local), Is.EqualTo("kosha content"));
            Assert.That(LocalFiles.IsReadOnly(local), Is.True);
            Assert.That(host.Log, Does.Contain("insert MX-1 Cover.sldprt"));
            var kept = Directory.GetFiles(Path.Combine(root, "kept"));
            Assert.That(kept.Any(f => File.ReadAllText(f) == "my local changes"), Is.True, "the old local copy is kept");
        }

        [Test]
        public async Task CheckIn_DrawingExportsAndUploadsPdf()
        {
            var drw = host.Add(Ws("Products", "MX-20 Frame.slddrw"), CadDocumentKind.Drawing, "drw-bytes",
                new Dictionary<string, string> { ["Number"] = "MX-20", ["Description"] = "FRAME" });
            var st = await session.DescribeAsync(drw);
            await session.CheckInAsync(st, "", "", "Initial drawing", false, false);

            var stored = server.Find("Kosha/Products", "MX-20 Frame.slddrw");
            Assert.That(stored, Is.Not.Null);
            Assert.That(stored.DrawingPdf, Is.Not.Null);
            Assert.That(System.Text.Encoding.ASCII.GetString(stored.DrawingPdf), Does.StartWith("%PDF-"));
        }

        [Test]
        public async Task BulkCreateAndUploadAssembly_IncludesSiblingDrawingsAndLinksSamePartNumber()
        {
            var p1 = host.Add(Path.Combine(root, "legacy", "1002-001.sldprt"), CadDocumentKind.Part, "part-bytes",
                new Dictionary<string, string> { ["Number"] = "\"SW-File Name\"", ["Description"] = "SHAFT" });
            host.Add(Path.Combine(root, "legacy", "1002-001.SLDDRW"), CadDocumentKind.Drawing, "part-drw-bytes");
            var asm = host.Add(Path.Combine(root, "legacy", "1002-000.sldasm"), CadDocumentKind.Assembly, "asm-bytes",
                new Dictionary<string, string> { ["Number"] = "\"SW-File Name\"", ["Description"] = "DRIVE UNIT" });
            host.Add(Path.Combine(root, "legacy", "1002-000.SLDDRW"), CadDocumentKind.Drawing, "asm-drw-bytes");
            host.References[asm.Path] = new List<CadDocument> { p1 };

            var outcome = await session.BulkCreateAndUploadAssemblyAsync(asm, new BulkUploadOptions
            {
                TargetKoshaFolder = "Products/Conveyors",
                ProjectCode = "PRJ-26-009",
                IncludeDrawings = true,
            });

            Assert.That(outcome.Errors, Is.Empty);
            Assert.That(outcome.CheckedIn.Select(x => x.FileName),
                Is.EqualTo(new[] { "1002-001.sldprt", "1002-001.SLDDRW", "1002-000.sldasm", "1002-000.SLDDRW" }));

            var drw1 = server.Find("Kosha/Products/Conveyors", "1002-001.SLDDRW");
            Assert.That(drw1, Is.Not.Null);
            Assert.That((string)drw1.Props["part_number"], Is.EqualTo("1002-001"));
            Assert.That((string)drw1.Props["Project"], Is.EqualTo("PRJ-26-009"));
            Assert.That(drw1.DrawingPdf, Is.Not.Null);

            var drwAsm = server.Find("Kosha/Products/Conveyors", "1002-000.SLDDRW");
            Assert.That(drwAsm, Is.Not.Null);
            Assert.That((string)drwAsm.Props["part_number"], Is.EqualTo("1002-000"));
            Assert.That(drwAsm.DrawingPdf, Is.Not.Null);
        }

        [Test]
        public async Task CopyTree_CopiesChildrenAndRemapsReferencesDeepestFirst_AndReusesMarkedParts()
        {
            var shaft = host.Add(Ws("Products", "MX-200-010 Shaft.sldprt"), CadDocumentKind.Part, "shaft",
                new Dictionary<string, string> { ["PartNo"] = "MX-200-010", ["Description"] = "SHAFT", ["Material"] = "Steel" });
            var bearing = host.Add(Ws("Products", "STD-BH-2208 Bearing.sldprt"), CadDocumentKind.Part, "bearing",
                new Dictionary<string, string> { ["PartNo"] = "STD-BH-2208", ["Description"] = "BEARING" });
            var sub = host.Add(Ws("Products", "MX-200-020 Gearbox.sldasm"), CadDocumentKind.Assembly, "sub");
            var root = host.Add(Ws("Products", "MX-200-000 Mixer.sldasm"), CadDocumentKind.Assembly, "root");
            host.References[sub.Path] = new List<CadDocument> { shaft, bearing };
            host.References[root.Path] = new List<CadDocument> { shaft, bearing, sub };
            host.Active = root;
            var originalActive = host.ActiveDocument;

            var outcome = await session.CopyTreeAsync(root, new CopyTreeOptions
            {
                TargetKoshaFolder = "Kosha/Products/Clones",
                PartNumberPrefix = "CL-200-",
                ProjectCode = "PRJ-26-020",
                CopySiblingDrawings = false,
                Overrides =
                {
                    [bearing.Path] = new CopyTreeItemOverride { Action = CopyTreeAction.Reuse },
                },
            });

            Assert.That(outcome.Errors, Is.Empty, outcome.Summary());
            Assert.That(outcome.Copied.Select(x => x.SourceFileName), Is.EqualTo(new[]
                { "MX-200-010 Shaft.sldprt", "MX-200-020 Gearbox.sldasm", "MX-200-000 Mixer.sldasm" }), "deepest first");
            Assert.That(outcome.Reused, Is.EqualTo(new[] { "STD-BH-2208 Bearing.sldprt" }));
            Assert.That(server.NumberPrefixes, Is.All.EqualTo("CL-200-"));
            Assert.That(server.NumberPrefixes.Count, Is.EqualTo(3), "one new number for every copied file");

            string copiedShaft = Ws("Products", "Clones", "MX-200-010 Shaft.sldprt");
            string copiedSub = Ws("Products", "Clones", "MX-200-020 Gearbox.sldasm");
            string copiedRoot = Ws("Products", "Clones", "MX-200-000 Mixer.sldasm");
            Assert.That(File.Exists(copiedShaft) && File.Exists(copiedSub) && File.Exists(copiedRoot), Is.True);
            Assert.That(File.Exists(shaft.Path) && File.Exists(bearing.Path) && File.Exists(root.Path), Is.True,
                "the originals stay untouched");
            Assert.That(server.Find("Kosha/Products/Clones", bearing.FileName), Is.Null, "a reused part is not uploaded");

            var shaftNumber = outcome.Copied.Single(x => x.SourceFileName == shaft.FileName).PartNumber;
            var subNumber = outcome.Copied.Single(x => x.SourceFileName == sub.FileName).PartNumber;
            var rootNumber = outcome.Copied.Single(x => x.SourceFileName == root.FileName).PartNumber;
            Assert.That(host.Props[copiedShaft]["PartNo"], Is.EqualTo(shaftNumber));
            Assert.That(host.Props[copiedShaft]["Number"], Is.EqualTo(shaftNumber));
            Assert.That(host.Props[copiedShaft]["Description"], Is.EqualTo("SHAFT"));
            Assert.That(host.Props[copiedShaft]["Project"], Is.EqualTo("PRJ-26-020"));
            Assert.That(host.Props[copiedSub]["PartNo"], Is.EqualTo(subNumber));
            Assert.That(host.Props[copiedRoot]["PartNo"], Is.EqualTo(rootNumber));

            Assert.That(host.CopyCalls.Select(c => c.SourcePath), Is.EqualTo(new[] { shaft.Path, sub.Path, root.Path }),
                "children are copied before their parent");
            var subMap = host.CopyCalls.Single(c => c.SourcePath == sub.Path).ChildReferenceMap;
            Assert.That(subMap[shaft.Path], Is.EqualTo(copiedShaft));
            Assert.That(subMap.ContainsKey(bearing.Path), Is.False, "a reused part keeps its original reference");
            var rootMap = host.CopyCalls.Single(c => c.SourcePath == root.Path).ChildReferenceMap;
            Assert.That(rootMap[shaft.Path], Is.EqualTo(copiedShaft));
            Assert.That(rootMap[sub.Path], Is.EqualTo(copiedSub));
            Assert.That(rootMap.ContainsKey(bearing.Path), Is.False);

            var savedRoot = server.Find("Kosha/Products/Clones", "MX-200-000 Mixer.sldasm");
            Assert.That(savedRoot, Is.Not.Null);
            Assert.That(savedRoot.PartNumber, Is.EqualTo(rootNumber));
            var structure = savedRoot.Structure;
            Assert.That(structure.Count(), Is.EqualTo(3));
            Assert.That((string)structure.First(l => (string)l["file"] == "MX-200-010 Shaft.sldprt")["part_number"],
                Is.EqualTo(shaftNumber));
            Assert.That((string)structure.First(l => (string)l["file"] == "MX-200-020 Gearbox.sldasm")["part_number"],
                Is.EqualTo(subNumber));
            Assert.That((string)structure.First(l => (string)l["file"] == "STD-BH-2208 Bearing.sldprt")["part_number"],
                Is.EqualTo("STD-BH-2208"));
            Assert.That(host.ActiveDocument.Path, Is.EqualTo(originalActive.Path), "the designer's document stays active");
        }

        [Test]
        public async Task CopyTree_CopiesSiblingDrawingWithRemappedModelReference()
        {
            var part = host.Add(Ws("Products", "MX-210-010 Bracket.sldprt"), CadDocumentKind.Part, "part-bytes",
                new Dictionary<string, string> { ["Number"] = "MX-210-010", ["Description"] = "BRACKET" });
            var drawing = host.Add(Ws("Products", "MX-210-010 Bracket.SLDDRW"), CadDocumentKind.Drawing, "drawing-bytes");

            var outcome = await session.CopyTreeAsync(part, new CopyTreeOptions
            {
                TargetKoshaFolder = "Kosha/Products/Clones",
                PartNumberPrefix = "CL-210-",
            });

            Assert.That(outcome.Errors, Is.Empty, outcome.Summary());
            string copiedPart = Ws("Products", "Clones", "MX-210-010 Bracket.sldprt");
            string copiedDrawing = Ws("Products", "Clones", "MX-210-010 Bracket.SLDDRW");
            Assert.That(File.Exists(copiedDrawing), Is.True);
            Assert.That(outcome.Copied.Select(x => x.SourceFileName),
                Is.EqualTo(new[] { "MX-210-010 Bracket.sldprt", "MX-210-010 Bracket.SLDDRW" }));

            var drawingCall = host.CopyCalls.Single(c => c.SourcePath == drawing.Path);
            Assert.That(drawingCall.TargetPath, Is.EqualTo(copiedDrawing));
            Assert.That(drawingCall.ChildReferenceMap[part.Path], Is.EqualTo(copiedPart),
                "the drawing's model reference follows the clone");

            var saved = server.Find("Kosha/Products/Clones", "MX-210-010 Bracket.SLDDRW");
            Assert.That(saved, Is.Not.Null);
            Assert.That(saved.PartNumber, Is.EqualTo(host.Props[copiedPart]["PartNo"]));
            Assert.That(saved.DrawingPdf, Is.Not.Null);
        }

        [Test]
        public async Task RenameOrMove_RelocatesOnServerMovesLocalFileAndUpdatesParentReferences()
        {
            var part = host.Add(Ws("Products", "MX-220-010 Pin.sldprt"), CadDocumentKind.Part, "pin",
                new Dictionary<string, string> { ["PartNo"] = "MX-220-010", ["Description"] = "PIN" });
            var parent = host.Add(Ws("Products", "MX-220-000 Frame.sldasm"), CadDocumentKind.Assembly, "frame");
            host.References[parent.Path] = new List<CadDocument> { part };
            await session.CheckInAsync(await session.DescribeAsync(part), "", "", "", false, false);
            await session.CheckInAsync(await session.DescribeAsync(parent), "", "", "", false, false);
            int parentId = server.Find("Kosha/Products", "MX-220-000 Frame.sldasm").Id;
            server.RelocateWhereUsed.Add(new
            {
                id = parentId, filename = "MX-220-000 Frame.sldasm", folder = "Kosha/Products",
            });

            string oldPath = part.Path;
            var outcome = await session.RenameOrMoveAsync(await session.DescribeAsync(part), "Kosha/Products/Frames",
                "MX-220-010 Pin Rev B.sldprt", "mx-220-010b", "Customer asked for a new record");

            Assert.That(server.Calls, Does.Contain("POST /api/addin/relocate"));
            Assert.That(outcome.Ok, Is.True, outcome.Summary());
            var saved = server.Find("Kosha/Products/Frames", "MX-220-010 Pin Rev B.sldprt");
            Assert.That(saved, Is.Not.Null);
            Assert.That(saved.PartNumber, Is.EqualTo("MX-220-010B"));

            Assert.That(outcome.NewPath, Is.EqualTo(Ws("Products", "Frames", "MX-220-010 Pin Rev B.sldprt")));
            Assert.That(File.Exists(outcome.NewPath), Is.True);
            Assert.That(File.Exists(oldPath), Is.False, "the old local file is gone, not duplicated");
            Assert.That(host.Props[outcome.NewPath]["PartNo"], Is.EqualTo("MX-220-010B"));

            Assert.That(host.ReplaceCalls.Count, Is.EqualTo(1));
            Assert.That(host.ReplaceCalls[0].ParentPath, Is.EqualTo(parent.Path));
            Assert.That(host.ReplaceCalls[0].OldChildPath, Is.EqualTo(oldPath));
            Assert.That(host.ReplaceCalls[0].NewChildPath, Is.EqualTo(outcome.NewPath));
            Assert.That(outcome.UpdatedReferences, Does.Contain("MX-220-000 Frame.sldasm"));
        }
    }

    public class SettingsAndRulesTests
    {
        [Test]
        public void WorkspaceMapping()
        {
            var ws = Path.Combine(Path.GetTempPath(), "kosha-ws-" + Guid.NewGuid().ToString("N"));
            var s = new KoshaSettings { WorkspaceRoot = ws };
            Assert.That(s.KoshaFolderFor(Path.Combine(ws, "Products", "Pumps", "a.dwg")), Is.EqualTo("Kosha/Products/Pumps"));
            Assert.That(s.KoshaFolderFor(Path.Combine(ws, "a.dwg")), Is.Null, "the workspace root itself is not a Kosha folder");
            Assert.That(s.KoshaFolderFor(Path.Combine(Path.GetTempPath(), "other", "a.dwg")), Is.Null);
            Assert.That(s.KoshaFolderFor(""), Is.Null);
        }

        [Test]
        public void LocalPathFor_MapsKoshaFoldersIntoTheWorkspace()
        {
            var ws = Path.Combine(Path.GetTempPath(), "kosha-local-" + Guid.NewGuid().ToString("N"));
            var s = new KoshaSettings { WorkspaceRoot = ws };
            Assert.That(s.LocalPathFor("Kosha/Products/Mixers", "X.sldprt"), Is.EqualTo(Path.Combine(ws, "Products", "Mixers", "X.sldprt")));
            Assert.That(s.LocalPathFor("Products/Mixers", "X.sldprt"), Is.EqualTo(Path.Combine(ws, "Products", "Mixers", "X.sldprt")));
            Assert.That(s.LocalPathFor("Projects/PRJ-26-001/MEC", "X.sldprt"),
                Is.EqualTo(Path.Combine(ws, "Projects", "PRJ-26-001", "MEC", "X.sldprt")));
            Assert.That(s.LocalPathFor("Kosha", "X.sldprt"), Is.EqualTo(Path.Combine(ws, "X.sldprt")));
            Assert.That(s.LocalPathFor("Kosha/Products", "X.sldprt"), Is.EqualTo(Path.Combine(ws, "Products", "X.sldprt")));
            Assert.That(s.LocalPathFor("Kosha/Products", ""), Is.Null);
            Assert.That(new KoshaSettings { WorkspaceRoot = "" }.LocalPathFor("Kosha/Products", "X.sldprt"), Is.Null);
        }

        [Test]
        public void SettingsSurviveARoundTrip_AndADamagedFile()
        {
            var dir = Path.Combine(Path.GetTempPath(), "kosha-set-" + Guid.NewGuid().ToString("N"));
            var file = Path.Combine(dir, "settings.json");
            var p = new MemoryOnlyTokenProtector();
            var s = KoshaSettings.Load(file, p);
            s.ServerUrl = "https://plm.example.com";
            s.Token = "secret-token";
            s.Save(p);
            Assert.That(File.ReadAllText(file), Does.Not.Contain("secret-token"), "the token is never written in plain text");
            Assert.That(KoshaSettings.Load(file, p).ServerUrl, Is.EqualTo("https://plm.example.com"));
            File.WriteAllText(file, "{ not json");
            Assert.That(KoshaSettings.Load(file, p).ServerUrl, Is.EqualTo("http://kosha-server:8080"));
            Directory.Delete(dir, true);
        }

        [TestCase("PartNo", "mx-1-2", "x.sldprt", ExpectedResult = "MX-1-2")]
        [TestCase("PART_NO", "SC-300-021", "x.dwg", ExpectedResult = "SC-300-021")]
        [TestCase("Number", "\"SW-File Name\"", "1002-0002-000-00-000.SLDASM", ExpectedResult = "1002-0002-000-00-000")]
        [TestCase("Number", "$PRP:\"SW-File Name\"", "CP-80-014 Bracket.sldprt", ExpectedResult = "CP-80-014")]
        [TestCase(null, null, "CP-80-014 Inlet Flange.dwg", ExpectedResult = "CP-80-014")]
        [TestCase(null, null, "notes.dwg", ExpectedResult = "")]
        public string PartNumberRules(string key, string value, string file)
        {
            var props = new Dictionary<string, string>();
            if (key != null) props[key] = value;
            return PartNumbers.PartNumberOf(props, file);
        }

        [Test]
        public void ReplaceKeepingOld_NeverLosesTheOldFile()
        {
            var dir = Path.Combine(Path.GetTempPath(), "kosha-rep-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var f = Path.Combine(dir, "a.dwg");
            File.WriteAllText(f, "old");
            LocalFiles.SetReadOnly(f, true);
            var kept = LocalFiles.ReplaceKeepingOld(f, System.Text.Encoding.UTF8.GetBytes("new"), Path.Combine(dir, "kept"));
            Assert.That(File.ReadAllText(f), Is.EqualTo("new"));
            Assert.That(File.ReadAllText(kept), Is.EqualTo("old"));
            Assert.That(File.Exists(f + ".kosha-new"), Is.False);
            Directory.Delete(dir, true);
        }

        [Test]
        public void ReplaceKeepingOld_LeavesNoHalfFile_WhenTheSwapFails()
        {
            var dir = Path.Combine(Path.GetTempPath(), "kosha-rep-" + Guid.NewGuid().ToString("N"));
            var target = Path.Combine(dir, "a.docx");
            Directory.CreateDirectory(target);          // a folder in the way: the new file cannot be moved there
            Assert.Catch(() => { LocalFiles.ReplaceKeepingOld(target, System.Text.Encoding.UTF8.GetBytes("new"), Path.Combine(dir, "kept")); });
            Assert.That(File.Exists(target + ".kosha-new"), Is.False, "the temporary file is removed");
            Directory.Delete(dir, true);
        }
    }
}
