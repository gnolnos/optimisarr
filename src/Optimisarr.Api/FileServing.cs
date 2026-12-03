using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.StaticFiles;
using Optimisarr.Core.Library;

namespace Optimisarr.Api;

internal static class FileServing
{
    // Containers AVPlayer / native <video> demux directly. Anything else (notably Matroska)
    // is passed through ffmpeg as a copy-codec remux to fragmented MP4 so iOS can play it.
    private static readonly HashSet<string> PlayerNativeContainers = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov",
    };

    // Video codecs the MP4 muxer carries with `-c copy`. Anything else (VP9, AV1, …) is left as the
    // raw container — remuxing it would fail, so we don't attempt it.
    internal static readonly HashSet<string> Mp4CopyVideo = new(StringComparer.OrdinalIgnoreCase)
    {
        "h264", "avc1", "hevc", "hev1", "hvc1", "mpeg4",
    };

    // Audio codecs the MP4 muxer accepts with `-c copy`. A track outside these drops audio (-an)
    // rather than aborting the remux (TrueHD/MLP/Vorbis/Opus would otherwise kill it).
    private static readonly HashSet<string> Mp4CopyAudioSafe = new(StringComparer.OrdinalIgnoreCase)
    {
        "aac", "mp3", "ac3", "eac3", "dts", "dca", "flac", "alac",
        "pcm_s16le", "pcm_s24le", "pcm_s32le",
    };

    public static IResult ServeLibraryFile(string path, string? libraryRoot)
    {
        var stream = OpenLibraryRead(path, libraryRoot);
        if (stream is null) return Results.NotFound();
        var contentType = new FileExtensionContentTypeProvider().TryGetContentType(path, out var resolved)
            ? resolved : "application/octet-stream";
        return Results.File(stream, contentType, enableRangeProcessing: true);
    }

    public static FileStream? OpenLibraryRead(string path, string? libraryRoot)
    {
        if (!LibraryPathSafety.IsSafeFile(path, libraryRoot)) return null;
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 128 * 1024, useAsync: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        if (!LibraryPathSafety.IsSafeFile(path, libraryRoot))
        {
            stream.Dispose();
            return null;
        }
        return stream;
    }

    /// <summary>
    /// Serves a media file from an absolute, database-sourced path with range support so the browser
    /// can seek video/audio. Returns 404 when the path is missing or the file no longer exists.
    /// </summary>
    public static IResult ServeFile(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return Results.NotFound();
        }

        var contentType = new FileExtensionContentTypeProvider().TryGetContentType(path, out var resolved)
            ? resolved
            : "application/octet-stream";
        return Results.File(path, contentType, enableRangeProcessing: true);
    }

    /// <summary>
    /// Serves a comparison side (original vs encoded) for the A/B players. Files whose container a
    /// native player can't demux (Matroska, …) are stream-remuxed copy-codec into fragmented MP4 by the
    /// server's ffmpeg — no re-encode, near-instant start, and only for playback; ordinary ranges and
    /// already-native containers keep the existing range-served path untouched.
    /// </summary>
    public static IResult ServeComparisonFile(string? path, string? libraryRoot = null)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return Results.NotFound();
        // Only gate library-rooted streams (media content), which had a safety check today. The
        // replacement/preview paths are DB-sourced absolute paths the old ServeFile served without a
        // gate, so mirror that to avoid a regression when remuxing them.
        if (libraryRoot is not null && !LibraryPathSafety.IsSafeFile(path, libraryRoot)) return Results.NotFound();

        // AVPlayer already plays these — serve as today (range-enabled, seekable, known length).
        if (PlayerNativeContainers.Contains(Path.GetExtension(path))) return Results.File(path, FileContentType(path), enableRangeProcessing: true);

        var tools = ResolveMediaTools();
        if (tools.Ffmpeg is null || tools.Ffprobe is null) return Results.File(path, FileContentType(path), enableRangeProcessing: true);

        var plan = RemuxPlanner.Plan(tools.Ffprobe, path);
        if (plan is null) return Results.File(path, FileContentType(path), enableRangeProcessing: true);

        return StreamRemux(tools.Ffmpeg, path, plan);
    }

    internal static bool IsAudioMp4CopySafe(string codec) => Mp4CopyAudioSafe.Contains(codec);

    private static string FileContentType(string path)
        => new FileExtensionContentTypeProvider().TryGetContentType(path, out var resolved)
            ? resolved
            : "application/octet-stream";

    private static (string? Ffmpeg, string? Ffprobe) ResolveMediaTools()
    {
        var ffmpeg = Environment.GetEnvironmentVariable("OPTIMISARR_FFMPEG") ?? "/usr/lib/jellyfin-ffmpeg/ffmpeg";
        var ffprobe = Environment.GetEnvironmentVariable("OPTIMISARR_FFPROBE");
        if (string.IsNullOrEmpty(ffprobe))
            ffprobe = File.Exists(ffmpeg) && Path.GetDirectoryName(ffmpeg) is { } dir && File.Exists(Path.Combine(dir, "ffprobe"))
                ? Path.Combine(dir, "ffprobe")
                : "/usr/lib/jellyfin-ffmpeg/ffprobe";
        if (File.Exists(ffmpeg) && File.Exists(ffprobe)) return (ffmpeg, ffprobe);
        return (FindOnPath("ffmpeg"), FindOnPath("ffprobe"));
    }

    private static string? FindOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (path is null) return null;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate)) return candidate;
            if (File.Exists(candidate + ".exe")) return candidate + ".exe";
        }
        return null;
    }

    private static IResult StreamRemux(string ffmpeg, string path, RemuxPlan plan)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel"); psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(path);
        psi.ArgumentList.Add("-map"); psi.ArgumentList.Add("0:v:0");
        // First audio track, optional. (Always first-audio — Maps a single audio stream by stream-type
        // so we never emit a bogus `0:<index>:0?` stream-specifier, which ffmpeg would reject.)
        if (plan.IncludeAudio) { psi.ArgumentList.Add("-map"); psi.ArgumentList.Add("0:a:0?"); }
        psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("copy");
        psi.ArgumentList.Add("-f"); psi.ArgumentList.Add("mp4");
        psi.ArgumentList.Add("-movflags"); psi.ArgumentList.Add("frag_keyframe+empty_moov+default_base_moof");
        psi.ArgumentList.Add("pipe:1");

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg refused to start");
        }
        catch (Exception)
        {
            // Couldn't launch ffmpeg at all — fall back to the raw stream so the player at least
            // attempts it (never worse than today).
            return Results.File(path, FileContentType(path), enableRangeProcessing: true);
        }

        // Drain stderr on a background task so ffmpeg's log never blocks the pipe.
        var stderr = process.StandardError.BaseStream;
        _ = Task.Run(() => { try { stderr.CopyTo(Stream.Null); } catch { } });

        return new RemuxResult(process, process.StandardOutput.BaseStream);
    }

    private sealed class RemuxResult : IResult
    {
        private readonly Process _process;
        private readonly Stream _body;
        public RemuxResult(Process process, Stream body) { _process = process; _body = body; }

        public async Task ExecuteAsync(HttpContext context)
        {
            context.Response.ContentType = "video/mp4";
            context.Response.ContentLength = null;
            context.Response.Headers["Accept-Ranges"] = "none";
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                await _body.CopyToAsync(context.Response.Body, context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                // client disconnected mid-stream
            }
            finally
            {
                try { _process.Kill(entireProcessTree: true); } catch { }
                try { _process.WaitForExit(1000); } catch { }
                _body.Dispose();
                _process.Dispose();
            }
        }
    }
}

/// <summary>Copy-remux decisions derived from one ffprobe scan of the source.</summary>
internal sealed record RemuxPlan(bool IncludeAudio, string AudioStreamIndex);

internal static class RemuxPlanner
{
    /// <summary>
    /// Probes the file once and returns the remux plan when a copy-codec MP4 remux is safe
    /// (video codec the MP4 muxer carries, audio either muxable or droppable); null means "do not
    /// remux — serve the raw container". Any probe failure also returns null (fail-open).
    /// </summary>
    public static RemuxPlan? Plan(string ffprobe, string path)
    {
        string csv;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffprobe,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-v"); psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-show_entries"); psi.ArgumentList.Add("stream=index,codec_type,codec_name");
            psi.ArgumentList.Add("-of"); psi.ArgumentList.Add("json");
            psi.ArgumentList.Add(path);
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("ffprobe refused to start");
            csv = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(3000)) { try { p.Kill(true); } catch { } }
        }
        catch (Exception)
        {
            return null;
        }

        // Parse the probe structurally (by key) rather than by column/line position: ffprobe emits fields
        // per stream in ITS canonical order, which is not the -show_entries order — positional parsing
        // mis-assigns codec_name to the wrong stream type.
        var (videoCodec, audioCodec, audioIndex) = ParseProbe(csv);
        return Decide(videoCodec, audioCodec, audioIndex);
    }

    /// <summary>Translates a probed source into a remux plan; null = don't remux, serve raw.</summary>
    internal static RemuxPlan? Decide(string? videoCodec, string? audioCodec, string? audioIndex)
    {
        if (videoCodec is null || !FileServing.Mp4CopyVideo.Contains(videoCodec)) return null;
        var includeAudio = audioCodec is not null && FileServing.IsAudioMp4CopySafe(audioCodec);
        return new RemuxPlan(includeAudio, audioIndex ?? "0");
    }

    internal static (string? VideoCodec, string? AudioCodec, string? AudioIndex) ParseProbe(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("streams", out var streams)) return (null, null, null);

        string? videoCodec = null;
        string? audioCodec = null;
        string? audioIndex = null;
        foreach (var stream in streams.EnumerateArray())
        {
            var type = stream.TryGetProperty("codec_type", out var t) ? t.GetString() : null;
            var codec = stream.TryGetProperty("codec_name", out var c) ? c.GetString() : null;
            var index = stream.TryGetProperty("index", out var i) ? i.GetInt32().ToString() : null;
            if (type == "video" && videoCodec is null) videoCodec = codec;
            else if (type == "audio" && audioCodec is null) { audioCodec = codec; audioIndex = index; }
        }
        return (videoCodec, audioCodec, audioIndex);
    }
}
