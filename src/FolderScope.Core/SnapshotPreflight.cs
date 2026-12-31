using System.Text.Json;

namespace FolderScope.Core;

// Bounded token buffer: validates envelope/counts without retaining a JSON DOM.
internal static class SnapshotPreflight
{
    // Positions refer to complete objects in the original UTF-8 stream, including any BOM.
    internal readonly record struct NodeBlock(long Start, long End, int Count);
    internal sealed class NodeLayout
    {
        internal long ArrayStart;
        internal long ArrayEnd;
        internal List<NodeBlock> Blocks { get; } = [];
        private long _start;
        private int _count;

        internal void StartObject(long position)
        {
            if (_count++ == 0) _start = position;
        }

        internal void EndObject(long position, bool flush = false)
        {
            if (_count == 0 || (!flush && position - _start < 256 * 1024)) return;
            Blocks.Add(new NodeBlock(_start, position, _count));
            _count = 0;
        }
    }

    public static NodeLayout? Validate(Stream stream, int maximumNodes, CancellationToken token, bool collectBlocks = false)
    {
        var layout = collectBlocks ? new NodeLayout() : null;
        var buffer = new byte[65536];
        // Utf8JsonReader expects the BOM to have been removed by the stream caller.
        var buffered = 0;
        while (buffered < 3)
        {
            token.ThrowIfCancellationRequested();
            var prefixRead = stream.Read(buffer, buffered, 3 - buffered);
            if (prefixRead == 0) break;
            buffered += prefixRead;
        }
        var hasBom = buffered == 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF;
        long bufferStart = hasBom ? 3 : 0;
        if (hasBom) buffered = 0;
        var state = new JsonReaderState();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? property = null;
        string? array = null;
        var nodes = 0;
        var issues = 0;
        var started = false;
        var ended = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var read = stream.Read(buffer, buffered, buffer.Length - buffered);
            var final = read == 0;
            buffered += read;
            var reader = new Utf8JsonReader(buffer.AsSpan(0, buffered), final, state);
            var ticks = 0;
            while (reader.Read())
            {
                if ((++ticks & 1023) == 0) token.ThrowIfCancellationRequested();
                if (!started)
                {
                    if (reader.TokenType != JsonTokenType.StartObject)
                        throw new InvalidDataException("Snapshot root must be an object.");
                    started = true;
                    continue;
                }
                if (reader.CurrentDepth == 0 && reader.TokenType == JsonTokenType.EndObject) ended = true;
                if (reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.PropertyName)
                {
                    property = reader.GetString();
                    if (property is "Schema" or "Nodes" or "Issues")
                        if (!seen.Add(property)) throw new InvalidDataException("Duplicate snapshot envelope property.");
                    continue;
                }
                if (property is not null && reader.CurrentDepth == 1)
                {
                    if (property == "Schema" && (reader.TokenType != JsonTokenType.String || reader.GetString() != "folderscope.scan.v1"))
                        throw new InvalidDataException("Unsupported scan schema; original FSP is not supported.");
                    if (property is "Nodes" or "Issues")
                    {
                        if (reader.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("Snapshot collection must be an array.");
                        array = property;
                        if (layout is not null && array == "Nodes")
                            layout.ArrayStart = bufferStart + reader.TokenStartIndex;
                    }
                    property = null;
                }
                if (array is not null && reader.CurrentDepth == 2 && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("Snapshot collection entry must be an object.");
                    if (array == "Nodes")
                    {
                        if (++nodes > maximumNodes) throw new InvalidDataException("Snapshot node safety limit exceeded.");
                        layout?.StartObject(bufferStart + reader.TokenStartIndex);
                    }
                    if (array == "Issues" && ++issues > 10000) throw new InvalidDataException("Snapshot error detail limit exceeded.");
                    // Validate tokens in a complete entry without running the envelope logic for each field.
                    // TrySkip leaves the reader in place when the entry spans buffers.
                    reader.TrySkip();
                }
                if (array == "Nodes" && reader.CurrentDepth == 2 && reader.TokenType == JsonTokenType.EndObject)
                    layout?.EndObject(bufferStart + reader.BytesConsumed);
                if (reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.EndArray)
                {
                    if (layout is not null && array == "Nodes")
                    {
                        layout.ArrayEnd = bufferStart + reader.TokenStartIndex;
                        layout.EndObject(layout.ArrayEnd, flush: true);
                    }
                    array = null;
                }
            }
            var consumed = checked((int)reader.BytesConsumed);
            state = reader.CurrentState;
            buffer.AsSpan(consumed, buffered - consumed).CopyTo(buffer);
            buffered -= consumed;
            bufferStart += consumed;
            if (final)
            {
                if (!started || !ended || !seen.Contains("Schema") || !seen.Contains("Nodes"))
                    throw new InvalidDataException("Snapshot envelope is incomplete.");
                return layout;
            }
            if (buffered == buffer.Length)
            {
                if (buffer.Length == 1024 * 1024) throw new InvalidDataException("Snapshot JSON token exceeds 1 MiB.");
                Array.Resize(ref buffer, buffer.Length * 2);
            }
        }
    }
}
