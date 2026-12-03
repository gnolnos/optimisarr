using Optimisarr.Api;

namespace Optimisarr.Tests;

public sealed class FileServingRemuxTests
{
    // Real ffprobe `-of json` output for an h264+aac MKV. ffprobe emits fields per stream in ITS OWN
    // order regardless of -show_entries order, which is exactly why we parse structurally by key.
    private const string ProbedMkv = """
        {
            "streams": [
                { "index": 0, "codec_name": "h264", "codec_type": "video" },
                { "index": 1, "codec_name": "aac", "codec_type": "audio" }
            ]
        }
        """;

    [Fact]
    public void ParseProbe_extracts_first_video_and_first_audio_with_indexes()
    {
        var (video, audio, audioIndex) = RemuxPlanner.ParseProbe(ProbedMkv);

        Assert.Equal("h264", video);
        Assert.Equal("aac", audio);
        Assert.Equal("1", audioIndex);
    }

    [Theory]
    [InlineData("h264", "aac", true)]
    [InlineData("hevc", "ac3", true)]
    [InlineData("hevc", "truehd", false)]   // TrueHD can't be copied into MP4 -> audio dropped, video kept
    [InlineData("hevc", "vorbis", false)]
    [InlineData("h264", null, false)]        // no audio track -> just video
    public void Decide_remuxes_supported_video_and_drops_uncopyable_audio(string video, string? audio, bool includeAudio)
    {
        var plan = RemuxPlanner.Decide(video, audio, "1");

        Assert.NotNull(plan);
        Assert.Equal(includeAudio, plan!.IncludeAudio);
        Assert.Equal("1", plan.AudioStreamIndex);
    }

    [Theory]
    [InlineData("vp9", "aac")]   // VP9 can't be copied into MP4 -> no remux
    [InlineData("av1", "opus")]
    [InlineData(null, "aac")]    // no video stream at all -> no remux
    public void Decide_leaves_unsupported_video_as_raw(string? video, string? audio)
    {
        Assert.Null(RemuxPlanner.Decide(video, audio, "1"));
    }
}
