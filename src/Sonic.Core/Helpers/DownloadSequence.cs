namespace Sonic.Core.Helpers;

/// <summary>Keys for <see cref="Models.DownloadRequest.SequenceKey"/>: one per batch that must download in order.</summary>
public static class DownloadSequence
{
    public static string NewKey(string prefix) => $"{prefix}-{Guid.NewGuid():N}";
}
