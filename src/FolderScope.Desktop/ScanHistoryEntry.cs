using System.IO;
using System.Text.Json;

namespace FolderScope.Desktop;

internal sealed record ScanHistoryEntry(string Path, string Target, DateTime FinishedUtc)
{
    public string Label => FinishedUtc.ToLocalTime().ToString("MM-dd HH:mm") + " · " + Target;
    public override string ToString() => Label;

    internal static ScanHistoryEntry Read(string snapshot)
    {
        // Reading the three menu labels does not require deserializing their directory previews.
        string? target = null;
        DateTime? time = null;
        using var stream = File.OpenRead(snapshot);
        var bytes = new byte[16384];
        var count = stream.Read(bytes);
        var prefix = bytes.AsSpan(0, count);
        if (prefix.StartsWith(System.Text.Encoding.UTF8.Preamble)) prefix = prefix[3..];
        var reader = new Utf8JsonReader(prefix, isFinalBlock: false, state: default);
        string? property = null;
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1)
                {
                    property = reader.GetString();
                    if (property == "Nodes") break;
                }
                else if (reader.TokenType == JsonTokenType.String && reader.CurrentDepth == 1)
                {
                    if (property == "RootPath") target = reader.GetString();
                    if (property == "FinishedUtc" && reader.TryGetDateTime(out var date)) time = date;
                    if (target is not null && time.HasValue) return new(snapshot, target, time.Value);
                }
            }
        }
        catch (JsonException) { }
        var overview = ScanHistoryOverview.TryRead(snapshot);
        return new(snapshot, target ?? overview?.RootPath ?? "扫描记录",
            time ?? overview?.FinishedUtc ?? File.GetLastWriteTimeUtc(snapshot));
    }
}
