// SPDX-License-Identifier: Apache-2.0
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Kosha.Client;

namespace Kosha.CadCore
{
    /// <summary>
    /// Works one CAD export job at a time on an unattended CAD computer: claims the oldest queued job from Kosha,
    /// downloads the file, opens it in the CAD program, exports what was asked for and uploads the files. PDF comes
    /// from <see cref="ICadHostPdf"/>, STEP and flat-pattern DXF from <see cref="ICadHostNeutrals"/>; a host that
    /// cannot make one of them leaves it out. A failure is reported to Kosha, so the person who asked sees why.
    /// </summary>
    public sealed class CadJobWorker
    {
        readonly ICadHost host;
        readonly KoshaApiClient api;

        public CadJobWorker(ICadHost host, KoshaApiClient api)
        {
            this.host = host ?? throw new ArgumentNullException(nameof(host));
            this.api = api ?? throw new ArgumentNullException(nameof(api));
        }

        /// <summary>
        /// Claims and works one job. False when the queue is empty. A job that could not be done is reported as
        /// failed and still returns true, because the worker was busy and should ask for the next one.
        /// </summary>
        public async Task<bool> RunOnceAsync(string workerName, CancellationToken ct = default)
        {
            var job = await api.ClaimCadJobAsync(workerName, ct).ConfigureAwait(false);
            if (job == null) return false;

            string folder = Path.Combine(Path.GetTempPath(), "kosha-cad-job-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(folder, SafeName(job.FileName));
            CadDocument doc = null;
            try
            {
                byte[] bytes = await api.DownloadAsync(job.DocumentId, job.LatestSha, ct).ConfigureAwait(false);
                Directory.CreateDirectory(folder);
                File.WriteAllBytes(path, bytes);
                doc = host.Open(path, KindOf(job.Ext));
                if (doc == null)
                    throw new KoshaException(host.ProgramName + " could not open " + job.FileName + ".", 0, "open_failed");

                var pdfHost = host as ICadHostPdf;
                var neutralHost = host as ICadHostNeutrals;
                byte[] pdf = job.Wants("pdf") && pdfHost != null ? pdfHost.ExportDrawingPdf(doc) : null;
                byte[] step = job.Wants("step") && neutralHost != null ? neutralHost.ExportStep(doc) : null;
                byte[] dxf = job.Wants("dxf") && neutralHost != null ? neutralHost.ExportSheetMetalDxf(doc) : null;
                byte[] preview = job.Wants("preview") ? host.ExportPreviewPng(doc) : null;
                if (pdf == null && step == null && dxf == null && preview == null)
                    throw new KoshaException(host.ProgramName + " produced none of the requested outputs for " + job.FileName + ".", 0, "empty_export");
                await api.CompleteCadJobAsync(job.Id, pdf, step, dxf, preview, ct).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                try { await api.FailCadJobAsync(job.Id, e.Message, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { /* the server keeps the job running; its claim can be retried */ }
            }
            finally
            {
                if (doc != null)
                {
                    try { host.Close(doc); } catch (Exception) { }
                }
                try { Directory.Delete(folder, true); } catch (Exception) { }
            }
            return true;
        }

        static CadDocumentKind KindOf(string ext)
        {
            switch ((ext ?? "").TrimStart('.').ToLowerInvariant())
            {
                case "sldasm": return CadDocumentKind.Assembly;
                case "slddrw":
                case "dwg":
                case "dxf": return CadDocumentKind.Drawing;
                case "sldprt":
                case "step":
                case "stp":
                case "stl": return CadDocumentKind.Part;
                default: return CadDocumentKind.Other;
            }
        }

        static string SafeName(string name)
        {
            name = Path.GetFileName(name ?? "");
            return string.IsNullOrEmpty(name) ? "model" : name;
        }
    }
}
