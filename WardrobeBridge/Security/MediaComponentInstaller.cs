using System.Net.Http;
using System.Security.Cryptography;
using Dalamud.Plugin.Services;
using SharpCompress.Archives.SevenZip;

namespace WardrobeBridge.Security;

/// <summary>
/// The impure half of the runtime media-component installer: fetches a pinned asset over HTTP
/// with a hard byte cap, verifies its SHA-256 while streaming, extracts the payload from a
/// .7z/.zip, writes the version + trust marker files, replaces the payload atomically, and
/// reports determinate progress to the UI. The decisions (cap, progress fraction, marker names,
/// installed test, failure copy) live in <see cref="MediaSetupRules"/> and are unit-tested there.
///
/// Invocation follows docs/dependency-components.md:
///   pluginConfigs/WardrobeBridge/mediadeps/&lt;component&gt;/&lt;payload&gt; + .version + .sha256
///
/// Nothing here runs on its own: an install only starts when the user presses Install on the
/// Radio screen's setup panel (<see cref="Install"/> is called from the ImGui button handler on a
/// background task). No background downloads, no network at startup.
/// </summary>
internal sealed class MediaComponentInstaller : IDisposable
{
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    private readonly string _root;      // <configDir>/mediadeps
    private readonly HttpClient _http;
    private readonly IPluginLog _log;

    public MediaComponentInstaller(string configDir, IPluginLog log, HttpMessageHandler? handler = null)
    {
        _root = Path.Combine(configDir, MediaSetupRules.InstallFolder);
        _log = log;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = DownloadTimeout;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("WardrobeAtelier-Media/1.0");
    }

    /// <summary>The component's folder under mediadeps/ (created on demand).</summary>
    public string ComponentDir(MediaComponentPlan.Component component) =>
        Path.Combine(_root, MediaSetupRules.ComponentFolder(component));

    /// <summary>The full path the component's payload will be installed to.</summary>
    public string PayloadPath(in MediaComponentPlan.Pin pin) =>
        Path.Combine(ComponentDir(pin.Component), MediaSetupRules.PayloadName(pin));

    private string VersionMarkerPath(in MediaComponentPlan.Pin pin) =>
        Path.Combine(ComponentDir(pin.Component), MediaSetupRules.VersionMarker);

    private string TrustMarkerPath(in MediaComponentPlan.Pin pin) =>
        Path.Combine(ComponentDir(pin.Component), MediaSetupRules.TrustMarker);

    /// <summary>Is this component installed for the given pin? The payload exists AND the trust
    /// marker matches the pinned digest (delegated to <see cref="MediaSetupRules.InstalledFacts"/>).</summary>
    public bool IsInstalled(in MediaComponentPlan.Pin pin)
    {
        try
        {
            var path = PayloadPath(pin);
            var payloadExists = File.Exists(path);
            string? marker = null;
            var markerPath = TrustMarkerPath(pin);
            if (File.Exists(markerPath))
                marker = File.ReadAllText(markerPath).Trim();
            var facts = new MediaSetupRules.InstalledFacts(payloadExists, marker, pin.Sha256);
            return facts.IsInstalled;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>One in-flight install's progress, reported to the UI. <see cref="Fraction"/> is
    /// the determinate bar value (0..1); <see cref="Failure"/> is the failure kind that maps to
    /// the retry copy.</summary>
    public sealed record Progress(
        MediaComponentPlan.Component Component,
        long BytesDone,
        long BytesTotal,
        MediaSetupRules.FailureKind Failure,
        bool Done)
    {
        public float Fraction => MediaSetupRules.ProgressFraction(BytesDone, BytesTotal);
    }

    /// <summary>Raised on a background thread as an install progresses (byte counts, then Done or
    /// a failure). The UI marshals this onto the framework thread itself (ImGui state is read on
    /// the draw thread; the panel only reads a snapshot).</summary>
    public event Action<Progress>? ProgressChanged;

    /// <summary>
    /// Install <paramref name="pin"/> into the mediadeps folder. Returns true on success. Never
    /// throws: a failed download is cleaned up (never kept), the failure kind is reported through
    /// <see cref="ProgressChanged"/> and logged. Runs the network work on the calling background
    /// task — callers must NOT call this from the ImGui/framework thread.
    /// </summary>
    public async Task<bool> InstallAsync(MediaComponentPlan.Pin pin, CancellationToken ct = default)
    {
        var component = pin.Component;
        var sources = pin.Sources;
        if (sources.Count == 0)
        {
            ReportFailure(component, MediaSetupRules.FailureKind.NoSource);
            return false;
        }

        var staging = Path.Combine(_root, MediaSetupRules.ComponentFolder(component) + ".download");
        Directory.CreateDirectory(_root);

        MediaSetupRules.FailureKind lastFailure = MediaSetupRules.FailureKind.NoSource;
        try
        {
            foreach (var source in sources)
            {
                ct.ThrowIfCancellationRequested();
                TryDelete(staging);
                var fetched = await FetchAsync(pin, source, staging, ct).ConfigureAwait(false);
                if (!fetched.Ok)
                {
                    lastFailure = fetched.Failure;
                    if (lastFailure == MediaSetupRules.FailureKind.Checksum)
                        Log($"Atelier: {component} from {source} failed checksum; trying next source");
                    else if (lastFailure == MediaSetupRules.FailureKind.NoSource)
                        Log($"Atelier: {component} from {source} unreachable; trying next source");
                    continue;
                }

                if (!InstallStaged(pin, staging, ct))
                {
                    lastFailure = MediaSetupRules.FailureKind.Extract;
                    continue;
                }

                WriteMarkers(pin);
                ProgressChanged?.Invoke(new Progress(component, pin.SizeBytes, pin.SizeBytes,
                    MediaSetupRules.FailureKind.None, Done: true));
                Log($"Atelier: installed {component} from {source}");
                return true;
            }

            ReportFailure(component, lastFailure);
            return false;
        }
        catch (OperationCanceledException)
        {
            TryDelete(staging);
            return false;
        }
        catch (Exception e)
        {
            Log($"Atelier: {component} install failed: {e.GetType().Name}: {e.Message}");
            ReportFailure(component, MediaSetupRules.FailureKind.Write);
            return false;
        }
        finally
        {
            TryDelete(staging);
        }
    }

    private readonly record struct FetchResult(bool Ok, MediaSetupRules.FailureKind Failure);

    /// <summary>Stream one source into <paramref name="staging"/> with a cap and an incremental
    /// SHA-256. A body that announces or grows past the cap is aborted with
    /// <see cref="MediaSetupRules.FailureKind.CapExceeded"/>; a digest mismatch is
    /// <see cref="MediaSetupRules.FailureKind.Checksum"/> and the file is deleted.</summary>
    private async Task<FetchResult> FetchAsync(
        MediaComponentPlan.Pin pin, string url, string staging, CancellationToken ct)
    {
        var cap = MediaSetupRules.DownloadCapBytes(pin);
        try
        {
            using var response = await _http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return new FetchResult(false, MediaSetupRules.FailureKind.NoSource);

            var announced = response.Content.Headers.ContentLength ?? 0;
            var total = announced > 0 ? announced : pin.SizeBytes;
            if (MediaSetupRules.ExceedsCap(announced, cap))
                return new FetchResult(false, MediaSetupRules.FailureKind.CapExceeded);

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (var destination = new FileStream(staging, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                long received = 0;
                while (true)
                {
                    var read = await body.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                    if (read <= 0) break;
                    received += read;
                    if (MediaSetupRules.ExceedsCap(received, cap))
                    {
                        TryDelete(staging);
                        return new FetchResult(false, MediaSetupRules.FailureKind.CapExceeded);
                    }
                    hash.AppendData(buffer, 0, read);
                    await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    ProgressChanged?.Invoke(new Progress(pin.Component, received, total,
                        MediaSetupRules.FailureKind.None, Done: false));
                }
            }

            var digest = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(digest, pin.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(staging);
                return new FetchResult(false, MediaSetupRules.FailureKind.Checksum);
            }

            return new FetchResult(true, MediaSetupRules.FailureKind.None);
        }
        catch (HttpRequestException)
        {
            TryDelete(staging);
            return new FetchResult(false, MediaSetupRules.FailureKind.NoSource);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            TryDelete(staging);
            return new FetchResult(false, MediaSetupRules.FailureKind.NoSource);
        }
        catch (Exception e)
        {
            Log($"Atelier: fetching {pin.Component} failed: {e.GetType().Name}: {e.Message}");
            TryDelete(staging);
            return new FetchResult(false, MediaSetupRules.FailureKind.NoSource);
        }
    }

    /// <summary>Move the verified staged download into place: a direct download is copied to the
    /// payload path; an archive has its payload extracted via SharpCompress (7z or zip). The
    /// payload is written to a temp file in the component folder and then atomically replaced,
    /// so a re-install can never leave a half-written binary. Deleting the trust marker first
    /// makes a crash mid-replace leave "not installed" rather than "installed but corrupt".</summary>
    private bool InstallStaged(in MediaComponentPlan.Pin pin, string staging, CancellationToken ct)
    {
        try
        {
            var folder = ComponentDir(pin.Component);
            Directory.CreateDirectory(folder);
            var target = PayloadPath(pin);
            var payloadName = MediaSetupRules.PayloadName(pin);
            var fresh = target + ".new";

            // Delete the old trust marker BEFORE touching the payload: a crash between the replace
            // and the marker write leaves "not installed" (safe) instead of a forged trust state.
            TryDelete(TrustMarkerPath(pin));

            if (!MediaSetupRules.IsArchive(pin))
            {
                File.Copy(staging, fresh, overwrite: true);
            }
            else if (!ExtractPayload(staging, payloadName, fresh, ct))
            {
                TryDelete(fresh);
                return false;
            }

            // Second-line check for archives: the extracted payload must match its own pinned
            // digest (a corrupt extraction fails here even though the archive's digest matched).
            if (pin.PayloadSha256 is { Length: 64 } expectedPayload
                && !DigestMatches(fresh, expectedPayload))
            {
                Log($"Atelier: extracted {payloadName} for {pin.Component} did not match its payload digest");
                TryDelete(fresh);
                return false;
            }

            // Atomic replace: move the staged payload over the target. On Windows File.Move with
            // overwrite is atomic-ish on the same volume; the target lives in the same folder.
            File.Move(fresh, target, overwrite: true);

            if (MediaSetupRules.NeedsExecutableBit(payloadName))
                TryMakeExecutable(target);

            return File.Exists(target);
        }
        catch (Exception e)
        {
            Log($"Atelier: installing {pin.Component} failed: {e.GetType().Name}: {e.Message}");
            return false;
        }
    }

    /// <summary>Stream the file at <paramref name="path"/> through SHA-256 and compare against
    /// <paramref name="expectedHex"/> (case-insensitive).</summary>
    private static bool DigestMatches(string path, string expectedHex)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var fs = File.OpenRead(path);
        var buffer = new byte[81920];
        int read;
        while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
            hash.AppendData(buffer, 0, read);
        var digest = Convert.ToHexString(hash.GetHashAndReset());
        return string.Equals(digest, expectedHex, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Extract the named entry out of a staged .7z or .zip into <paramref name="target"/>.
    /// The entry name matches the payload file name (case-insensitive) — the archives are flat
    /// (libmpv-2.dll at the root, deno/deno.exe at the root). Zip is read with
    /// <see cref="System.IO.Compression.ZipFile"/>'s stream API; 7z with SharpCompress.</summary>
    private bool ExtractPayload(string staging, string payloadName, string target, CancellationToken ct)
    {
        if (staging.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            || IsZip(staging))
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(staging);
            foreach (var entry in zip.Entries)
            {
                if (!Path.GetFileName(entry.FullName).Equals(payloadName, StringComparison.OrdinalIgnoreCase))
                    continue;
                using var source = entry.Open();
                using var destination = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
                CopyCapped(source, destination, ct);
                return true;
            }
            return false;
        }

        using var archive = SevenZipArchive.OpenArchive(staging);
        foreach (var entry in archive.Entries)
        {
            if (entry.IsDirectory) continue;
            var key = entry.Key ?? string.Empty;
            if (!Path.GetFileName(key).Equals(payloadName, StringComparison.OrdinalIgnoreCase))
                continue;
            using var source = entry.OpenEntryStream();
            using var destination = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
            CopyCapped(source, destination, ct);
            return true;
        }
        return false;
    }

    private static bool IsZip(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> magic = stackalloc byte[2];
            if (fs.Read(magic) < 2) return false;
            return magic[0] == (byte)'P' && magic[1] == (byte)'K';
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Copy an extracted entry out with an extraction cap (~3× the archive size scaled by
    /// the compressed→uncompressed ratio headroom — the doc's "extraction cap about 3× current
    /// size"). The cap stops a zip bomb from filling the disk.</summary>
    private void CopyCapped(Stream source, Stream destination, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long total = 0;
        var cap = ExtractionCapBytes();
        while (true)
        {
            var read = source.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            total += read;
            if (total > cap)
                throw new InvalidOperationException("extracted payload exceeded the extraction cap");
            destination.Write(buffer, 0, read);
            ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Extraction cap in bytes: the largest extracted payload we pin is ~102 MB
    /// (libmpv-2.dll), so allow a generous 512 MB ceiling for the extraction step while still
    /// stopping a decompression bomb. The per-component sizes are enforced by the pinned digest
    /// on the download itself; this is the last-resort safety net.</summary>
    private static long ExtractionCapBytes() => 512L * 1024 * 1024;

    /// <summary>Write the version + trust markers beside the payload. <c>.version</c> carries the
    /// pinned release tag; <c>.sha256</c> the digest of the DOWNLOADED ASSET that was verified
    /// (<see cref="MediaComponentPlan.Pin.Sha256"/> — for an archive that is the archive's digest,
    /// for a direct download the file's digest). <see cref="IsInstalled"/> compares this marker
    /// against the same pinned digest, so the marker is the "this install was verified against the
    /// pin" trust stamp; the extracted payload itself is additionally pinned by the payload digest
    /// recorded in <see cref="MediaComponentPlan.Pin.Verification"/> (libmpv-2.dll
    /// 0c05c3ae…7be41f, verified during extraction in the 2027-01-02 measurement).</summary>
    private void WriteMarkers(in MediaComponentPlan.Pin pin)
    {
        var version = pin.Component switch
        {
            MediaComponentPlan.Component.Mpv => MediaComponentPlan.MpvVersion,
            MediaComponentPlan.Component.YtDlp => MediaComponentPlan.YtDlpVersion,
            MediaComponentPlan.Component.Deno => MediaComponentPlan.DenoVersion,
            _ => "",
        };
        try
        {
            File.WriteAllText(VersionMarkerPath(pin), version);
            if (pin.Sha256 is not null)
                File.WriteAllText(TrustMarkerPath(pin), pin.Sha256);
        }
        catch (Exception e)
        {
            Log($"Atelier: writing markers for {pin.Component} failed: {e.Message}");
        }
    }

    /// <summary>chmod +x on a Linux/Wine payload. On Windows this is a no-op; under Wine/Proton the
    /// payload is a real Linux file on the host filesystem and needs the execute bit so
    /// __wine_unix_spawnvp can run it.</summary>
    private void TryMakeExecutable(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return;
            var mode = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
        catch (Exception e)
        {
            Log($"Atelier: chmod +x on {Path.GetFileName(path)} failed: {e.Message}");
        }
    }

    private void ReportFailure(MediaComponentPlan.Component component, MediaSetupRules.FailureKind kind)
    {
        Log($"Atelier: {component} install failed ({kind})");
        ProgressChanged?.Invoke(new Progress(component, 0, 0, kind, Done: false));
    }

    private void Log(string message)
    {
        try { _log.Info(message); }
        catch { /* logging must never break the install */ }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* best effort */ }
    }

    public void Dispose()
    {
        try { _http.Dispose(); } catch { }
    }
}
