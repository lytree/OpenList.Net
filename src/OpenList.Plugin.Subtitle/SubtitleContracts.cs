using OpenList.Plugin.Abstractions;

namespace OpenList.Plugin.Subtitle;

/// <summary>Provider IDs are scoped to the selected provider and are not resource or playback IDs.</summary>
public interface ISubtitlePlugin : IOpenListPlugin
{
    Task<SubtitleSearchResult> SearchAsync(SubtitleSearchRequest request, PluginInvocationContext context, CancellationToken ct);
    Task<SubtitleDownloadResult> DownloadAsync(SubtitleDownloadRequest request, PluginInvocationContext context, CancellationToken ct);
}

public enum SubtitleFormat { Srt, WebVtt, Ass }
public sealed record SubtitleSearchRequest(string WorkId, string PlaybackUnitId, string Title,
    string Language, int? Season = null, int? Episode = null, TimeSpan? Duration = null);
public sealed record SubtitleCandidate(string CandidateId, string Language, SubtitleFormat Format,
    string Version, int? Season = null, int? Episode = null, long? Size = null, TimeSpan? Duration = null);
public sealed record SubtitleSearchResult(IReadOnlyList<SubtitleCandidate> Candidates);
public sealed record SubtitleDownloadRequest(SubtitleSearchRequest Search, SubtitleCandidate Candidate, long MaxBytes);
/// <summary>Caller disposes the provider stream. The host checks bytes, format and episode before offering a candidate.</summary>
public sealed record SubtitleDownloadResult(SubtitleCandidate Candidate, Stream Content);
/// <summary>Verified bytes are only a candidate; publication/write requires a separate source decision.</summary>
public sealed record VerifiedSubtitleContent(SubtitleCandidate Candidate, ReadOnlyMemory<byte> Content);
