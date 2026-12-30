using System.Globalization;
using System.Text.Json;

namespace OpenList.Infrastructure.Transcode;

/// <summary>章节信息（来自容器内嵌 chapters）。</summary>
public sealed record MediaChapter(double StartSeconds, double EndSeconds, string? Title);

/// <summary>视频流（ffprobe 一条 <c>codec_type=video</c> 且不是封面附图的流）。</summary>
public sealed record MediaVideoStream(
    int Index,
    string Codec,
    string? Profile,
    int? Level,
    int Width,
    int Height,
    int Rotation,
    double SampleAspect,
    double Fps,
    int? BitDepth,
    string? PixelFormat,
    bool IsHdr,
    bool IsDolbyVision,
    double? Bitrate)
{
    /// <summary>ffprobe 场序；只有明确 tt/bb/tb/bt 才判定交错，未知值不触发转码。</summary>
    public string? FieldOrder { get; init; }
    public bool IsInterlaced => MediaNaming.IsInterlacedFieldOrder(FieldOrder);

    /// <summary>方形像素下的显示尺寸（已考虑旋转与像素宽高比）。</summary>
    public VideoGeometry.FrameSize DisplaySize
        => VideoGeometry.DisplaySize(Width, Height, Rotation, SampleAspect);
}

/// <summary>音频流。</summary>
public sealed record MediaAudioStream(
    int Index,
    string Codec,
    string? Profile,
    int Channels,
    int SampleRate,
    string? Language,
    string? Title,
    bool IsDefault,
    double? Bitrate);

/// <summary>字幕流（内封；外挂字幕由媒体域另行匹配）。</summary>
public sealed record MediaSubtitleStream(
    int Index,
    string Codec,
    string? Language,
    string? Title,
    bool IsDefault,
    bool IsForced,
    bool IsExternal = false);

/// <summary>
/// 一次完整 ffprobe 得到的技术元数据（播放决策的输入，不依赖数据库）。
/// </summary>
/// <param name="Container">归一化容器名（<c>mp4</c> / <c>mkv</c> / <c>webm</c> / <c>mpegts</c> ...）。</param>
/// <param name="FormatName">ffprobe 原始 <c>format_name</c>（逗号分隔的别名串）。</param>
/// <param name="DurationSeconds">片长（秒）；无法取得时为 0。</param>
/// <param name="Bitrate">总码率（bit/s）；未知时为 0。</param>
public sealed record MediaInfo(
    string Container,
    string FormatName,
    double DurationSeconds,
    double Bitrate,
    IReadOnlyList<MediaVideoStream> Video,
    IReadOnlyList<MediaAudioStream> Audio,
    IReadOnlyList<MediaSubtitleStream> Subtitle,
    IReadOnlyList<MediaChapter> Chapters)
{
    /// <summary>主视频流（首条）。</summary>
    public MediaVideoStream? PrimaryVideo => Video.Count > 0 ? Video[0] : null;

    /// <summary>默认音轨：优先 disposition.default，其次第一条。</summary>
    public MediaAudioStream? DefaultAudio
        => Audio.FirstOrDefault(a => a.IsDefault) ?? (Audio.Count > 0 ? Audio[0] : null);
}

/// <summary>容器 / 编码名称归一化（客户端能力与探测结果两边都过这里，比较才稳定）。</summary>
public static class MediaNaming
{
    public static bool IsInterlacedFieldOrder(string? fieldOrder)
        => fieldOrder?.Trim().ToLowerInvariant() is "tt" or "bb" or "tb" or "bt";

    /// <summary>
    /// 把 ffprobe 的 <c>format_name</c>（逗号分隔别名串）归一为稳定容器名。
    /// <para>
    /// MKV 与 WebM 共用 <c>matroska,webm</c> 这个 format_name，单看 JSON 分不开；
    /// 因此允许传入源文件路径，用扩展名区分（<c>.webm</c> → webm，其余 matroska → mkv）。
    /// </para>
    /// </summary>
    public static string NormalizeContainer(string? formatName, string? sourcePath = null)
    {
        if (string.IsNullOrWhiteSpace(formatName)) return "unknown";
        var value = formatName.Trim().ToLowerInvariant();
        if (value.Contains("matroska", StringComparison.Ordinal) || value.Contains("webm", StringComparison.Ordinal))
        {
            var extension = Path.GetExtension(sourcePath ?? string.Empty);
            if (string.Equals(extension, ".webm", StringComparison.OrdinalIgnoreCase)) return "webm";
            // 极少数 ffmpeg 版本只报 "webm"（不带 matroska 别名）。
            if (value == "webm") return "webm";
            return "mkv";
        }
        if (value.Contains("mp4", StringComparison.Ordinal) || value.Contains("mov", StringComparison.Ordinal) ||
            value.Contains("3gp", StringComparison.Ordinal) || value.Contains("m4a", StringComparison.Ordinal))
            return "mp4";
        if (value.Contains("mpegts", StringComparison.Ordinal)) return "mpegts";
        if (value.Contains("avi", StringComparison.Ordinal)) return "avi";
        if (value.Contains("flv", StringComparison.Ordinal)) return "flv";
        if (value.Contains("ogg", StringComparison.Ordinal)) return "ogg";
        if (value.Contains("mp3", StringComparison.Ordinal)) return "mp3";
        if (value.Contains("flac", StringComparison.Ordinal)) return "flac";
        if (value.Contains("wav", StringComparison.Ordinal)) return "wav";
        if (value.Contains("aac", StringComparison.Ordinal)) return "aac";
        if (value.Contains("hls", StringComparison.Ordinal)) return "hls";
        return value.Split(',')[0].Trim();
    }

    /// <summary>客户端能力里用户可能写的容器别名（<c>matroska</c>、<c>mov</c>）也归一化。</summary>
    public static string NormalizeContainerAlias(string? container)
    {
        if (string.IsNullOrWhiteSpace(container)) return "unknown";
        var value = container.Trim().ToLowerInvariant();
        return value switch
        {
            "matroska" => "mkv",
            "quicktime" or "m4v" => "mp4",
            "mpeg-ts" or "ts" => "mpegts",
            _ => NormalizeContainer(value),
        };
    }

    /// <summary>编码名归一化：ffprobe 名与客户端常见写法（avc1 / h265 / av01）统一。</summary>
    public static string NormalizeCodec(string? codec)
    {
        if (string.IsNullOrWhiteSpace(codec)) return "unknown";
        var value = codec.Trim().ToLowerInvariant();
        return value switch
        {
            "avc" or "avc1" or "h264" or "x264" => "h264",
            "h265" or "hevc" or "hev1" or "hvc1" or "x265" => "hevc",
            "av01" or "av1" => "av1",
            "vp09" or "vp9" => "vp9",
            "vp08" or "vp8" => "vp8",
            "mp4a" or "aac" => "aac",
            "ac-3" or "ac3" => "ac3",
            "e-ac-3" or "eac3" or "ec-3" => "eac3",
            "dca" or "dts" => "dts",
            "true-hd" or "truehd" => "truehd",
            "vorbis" => "vorbis",
            "opus" => "opus",
            "mpeg2video" or "mpeg2" => "mpeg2",
            "subrip" or "srt" => "subrip",
            "ass" or "ssa" => "ass",
            "hdmv_pgs_subtitle" or "pgs" => "pgs",
            "dvd_subtitle" or "vobsub" => "dvdsub",
            "mov_text" => "mov_text",
            "webvtt" or "web_vtt" => "webvtt",
            _ => value,
        };
    }

    /// <summary>是否为浏览器 / 常见客户端能直接解的内封文本字幕编码。</summary>
    public static bool IsTextSubtitle(string? codec)
    {
        var normalized = NormalizeCodec(codec);
        return normalized is "subrip" or "ass" or "ssa" or "mov_text" or "webvtt" or "srt";
    }
}

/// <summary>
/// ffprobe JSON（<c>-show_format -show_streams -show_chapters -of json</c>）解析器。
/// <para>
/// 解析只依赖 ffprobe 的稳定字段；缺字段一律给保守默认值，不因为一个可选字段缺失
/// 把整份探测判失败（那样会让一个能播的文件被判成不可播放）。
/// </para>
/// </summary>
public static class MediaProbeParser
{
    /// <summary>解析 ffprobe 输出；JSON 非法或没有可用视频/音频流时返回 null。</summary>
    /// <param name="json">ffprobe <c>-of json</c> 输出。</param>
    /// <param name="sourcePath">源文件路径（可选，仅用于区分 matroska 家族里的 webm / mkv）。</param>
    public static MediaInfo? Parse(string? json, string? sourcePath = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return ParseRoot(doc.RootElement, sourcePath);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static MediaInfo? ParseRoot(JsonElement root, string? sourcePath)
    {
        var container = "unknown";
        var formatName = string.Empty;
        var duration = 0d;
        var bitrate = 0d;

        if (root.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.Object)
        {
            formatName = ReadString(format, "format_name") ?? string.Empty;
            container = MediaNaming.NormalizeContainer(formatName, sourcePath);
            duration = ReadDouble(format, "duration") ?? 0d;
            bitrate = ReadDouble(format, "bit_rate") ?? 0d;
        }

        var videos = new List<MediaVideoStream>();
        var audios = new List<MediaAudioStream>();
        var subtitles = new List<MediaSubtitleStream>();
        var subtitleIndex = 0;

        if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var stream in streams.EnumerateArray())
            {
                if (stream.ValueKind != JsonValueKind.Object) continue;
                var type = ReadString(stream, "codec_type");
                var index = ReadInt(stream, "index") ?? -1;
                var codec = MediaNaming.NormalizeCodec(ReadString(stream, "codec_name"));
                var disposition = stream.TryGetProperty("disposition", out var disp) && disp.ValueKind == JsonValueKind.Object
                    ? disp
                    : default;
                var isDefault = ReadDisposition(disposition, "default");
                var isForced = ReadDisposition(disposition, "forced");

                switch (type)
                {
                    case "video":
                        // 封面图（mp3 / mkv 内嵌 attached_pic）也是 video 流，但绝不是正片。
                        if (ReadDisposition(disposition, "attached_pic")) continue;
                        var width = ReadInt(stream, "width") ?? 0;
                        var height = ReadInt(stream, "height") ?? 0;
                        if (width <= 0 || height <= 0) continue;
                        var fps = ReadFrameRate(stream);
                        var bitDepth = ReadBitDepth(stream);
                        var transfer = ReadString(stream, "color_transfer");
                        var (dolbyVision, hdrSideData) = ReadDovi(stream);
                        var isHdr = hdrSideData ||
                                    string.Equals(transfer, "smpte2084", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(transfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase);
                        if (dolbyVision) isHdr = true;
                        var tags = ReadTags(stream);
                        var streamDuration = ReadDouble(stream, "duration") ?? 0d;
                        if (duration <= 0 && streamDuration > 0) duration = streamDuration;
                        videos.Add(new MediaVideoStream(
                            index,
                            codec,
                            ReadString(stream, "profile"),
                            ReadInt(stream, "level"),
                            width,
                            height,
                            ReadRotation(stream, tags),
                            ReadSampleAspect(stream),
                            fps,
                            bitDepth,
                            ReadString(stream, "pix_fmt"),
                            isHdr,
                            dolbyVision,
                            ReadDouble(stream, "bit_rate")) { FieldOrder = ReadString(stream, "field_order") });
                        break;

                    case "audio":
                        var audioDuration = ReadDouble(stream, "duration") ?? 0d;
                        if (duration <= 0 && audioDuration > 0) duration = audioDuration;
                        var audioTags = ReadTags(stream);
                        audios.Add(new MediaAudioStream(
                            index,
                            codec,
                            ReadString(stream, "profile"),
                            ReadInt(stream, "channels") ?? 0,
                            ReadInt(stream, "sample_rate") ?? 0,
                            FirstNonEmpty(ReadString(audioTags, "language"), ReadString(stream, "language")),
                            FirstNonEmpty(ReadString(audioTags, "title"), ReadString(stream, "title")),
                            isDefault,
                            ReadDouble(stream, "bit_rate")));
                        break;

                    case "subtitle":
                        var subTags = ReadTags(stream);
                        subtitles.Add(new MediaSubtitleStream(
                            index,
                            codec,
                            FirstNonEmpty(ReadString(subTags, "language"), ReadString(stream, "language")),
                            FirstNonEmpty(ReadString(subTags, "title"), ReadString(stream, "title")),
                            isDefault,
                            isForced));
                        subtitleIndex++;
                        break;
                }
            }
        }

        var chapters = new List<MediaChapter>();
        if (root.TryGetProperty("chapters", out var chapterArray) && chapterArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var chapter in chapterArray.EnumerateArray())
            {
                if (chapter.ValueKind != JsonValueKind.Object) continue;
                var start = ReadDouble(chapter, "start_time") ?? 0d;
                var end = ReadDouble(chapter, "end_time") ?? start;
                var title = chapter.TryGetProperty("tags", out var chapterTags) && chapterTags.ValueKind == JsonValueKind.Object
                    ? ReadString(chapterTags, "title")
                    : null;
                chapters.Add(new MediaChapter(start, Math.Max(start, end), title));
            }
        }

        if (videos.Count == 0 && audios.Count == 0) return null;
        _ = subtitleIndex;

        if (duration <= 0) duration = 0;
        var parsed = new MediaInfo(container, formatName, duration, bitrate, videos, audios, subtitles, chapters);
        return parsed;
    }

    private static string? ReadString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    private static double? ReadDouble(JsonElement element, string name)
    {
        var text = ReadString(element, name);
        if (string.IsNullOrWhiteSpace(text)) return null;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static int? ReadInt(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        var text = ReadString(element, name);
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private static bool ReadDisposition(JsonElement disposition, string name)
    {
        if (disposition.ValueKind != JsonValueKind.Object || !disposition.TryGetProperty(name, out var value)) return false;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number != 0;
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) return value.GetBoolean();
        return false;
    }

    private static JsonElement ReadTags(JsonElement stream)
        => stream.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object ? tags : default;

    private static string? FirstNonEmpty(string? first, string? second)
        => !string.IsNullOrWhiteSpace(first) ? first : !string.IsNullOrWhiteSpace(second) ? second : null;

    private static double ReadFrameRate(JsonElement stream)
    {
        foreach (var name in new[] { "avg_frame_rate", "r_frame_rate" })
        {
            var fps = ParseFrameRate(ReadString(stream, name));
            if (fps > 0) return fps;
        }
        return 0d;
    }

    /// <summary>解析 ffprobe 帧率写法（<c>24000/1001</c> 或 <c>25</c>）；解不出返回 0。</summary>
    internal static double ParseFrameRate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0d;
        var text = value.Trim();
        var slash = text.IndexOf('/');
        if (slash < 0)
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var plain) && plain > 0 ? plain : 0d;
        if (!double.TryParse(text[..slash], NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator) ||
            !double.TryParse(text[(slash + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator) ||
            numerator <= 0 || denominator <= 0)
            return 0d;
        return numerator / denominator;
    }

    private static double ReadSampleAspect(JsonElement stream)
    {
        var raw = ReadString(stream, "sample_aspect_ratio");
        return VideoGeometry.ParseSampleAspect(raw);
    }

    private static int ReadRotation(JsonElement stream, JsonElement tags)
    {
        if (stream.TryGetProperty("side_data_list", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                var rotation = ReadDouble(item, "rotation");
                if (rotation is { } value) return VideoGeometry.Normalize((int)Math.Round(value));
            }
        }
        if (tags.ValueKind == JsonValueKind.Object && tags.TryGetProperty("rotate", out var tag))
        {
            var text = tag.ValueKind == JsonValueKind.Number ? tag.GetRawText() : tag.GetString();
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var degrees))
                return VideoGeometry.Normalize((int)Math.Round(degrees));
        }
        return 0;
    }

    private static int? ReadBitDepth(JsonElement stream)
    {
        var raw = ReadInt(stream, "bits_per_raw_sample") ?? ReadInt(stream, "bits_per_sample");
        if (raw is > 0 and <= 16) return raw;
        // 部分 ffprobe 版本不给位深字段，从像素格式名推断（yuv420p10le / p010le）。
        var pixFmt = ReadString(stream, "pix_fmt")?.ToLowerInvariant() ?? string.Empty;
        if (pixFmt.Contains("12", StringComparison.Ordinal)) return 12;
        if (pixFmt.Contains("10", StringComparison.Ordinal)) return 10;
        return null;
    }

    private static (bool DolbyVision, bool HdrSideData) ReadDovi(JsonElement stream)
    {
        var dovi = false;
        var hdr = false;
        if (stream.TryGetProperty("side_data_list", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var sideType = ReadString(item, "side_data_type") ?? string.Empty;
                if (sideType.Contains("DOVI", StringComparison.OrdinalIgnoreCase) ||
                    sideType.Contains("Dolby Vision", StringComparison.OrdinalIgnoreCase))
                    dovi = true;
                if (item.TryGetProperty("red_x", out _) || item.TryGetProperty("max_content", out _) ||
                    sideType.Contains("Mastering display", StringComparison.OrdinalIgnoreCase))
                    hdr = true;
            }
        }
        var tag = ReadString(stream, "codec_tag_string");
        if (!string.IsNullOrEmpty(tag) && (tag.Equals("dvh1", StringComparison.OrdinalIgnoreCase) || tag.Equals("dvhe", StringComparison.OrdinalIgnoreCase)))
            dovi = true;
        return (dovi, hdr);
    }
}
