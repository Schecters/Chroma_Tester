using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Chroma19036.Station.Services;

namespace Chroma19036.Station.Api;

/// <summary>SSE /api/v1/events — ส่งเป็น "event: &lt;type&gt;\ndata: &lt;json&gt;\n\n"</summary>
public sealed class SseHub
{
    readonly ConcurrentDictionary<Guid, Channel<string>> subs = new();

    public int ClientCount => subs.Count;

    public void Publish(string type, object? data)
    {
        if (subs.IsEmpty) return;
        var frame = $"event: {type}\ndata: {JsonSerializer.Serialize(data, StationSettings.JsonCompact)}\n\n";
        foreach (var ch in subs.Values) ch.Writer.TryWrite(frame);
    }

    public (Guid Id, ChannelReader<string> Reader) Subscribe()
    {
        var ch = Channel.CreateBounded<string>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest });
        var id = Guid.NewGuid();
        subs[id] = ch;
        return (id, ch.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (subs.TryRemove(id, out var ch)) ch.Writer.TryComplete();
    }
}
