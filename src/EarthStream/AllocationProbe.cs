using System.Diagnostics.Tracing;

namespace EarthStream;

/// <summary>
/// Which objects the process makes most of, sampled by the runtime about every 100 KB (frame probe with
/// predictTelemetry only). The small ones are what a collection has to move, and so what makes its pause.
/// </summary>
internal sealed class AllocationProbe : EventListener
{
    private const EventKeywords GcKeyword = (EventKeywords)0x1;
    private readonly Lock _gate = new();
    private Dictionary<string, long>? _small, _large, _sizes;
    private DateTime _stopAsked, _stopped;
    private double _stopMs;
    private string _pauses = "";
    private readonly System.Text.StringBuilder _stages = new();

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, EventLevel.Verbose, GcKeyword);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventName == null)
            return;
        if (e.EventName.StartsWith("GCSuspendEEBegin", StringComparison.Ordinal))
            _stopAsked = e.TimeStamp;
        else if (e.EventName.StartsWith("GCSuspendEEEnd", StringComparison.Ordinal))
        {
            _stopped = e.TimeStamp;
            _stages.Clear();
            if (_stopAsked != default) _stopMs = (_stopped - _stopAsked).TotalMilliseconds;
        }
        else if (e.EventName.StartsWith("GCRestartEEEnd", StringComparison.Ordinal) && _stopped != default)
        {
            double held = (e.TimeStamp - _stopped).TotalMilliseconds;
            if (_stopMs + held >= 5)
                lock (_gate)
                    _pauses += $" {_stopMs:F1}+{held:F1}" + (held >= 12 ? $" [{_stages}]" : "");
        }
        else if (!e.EventName.StartsWith("GCAllocationTick", StringComparison.Ordinal) && _stopped != default && _stages.Length < 1200)
        {
            // Which roots had been followed by when (GCMarkWithType: 0 stacks, 1 finalizer, 2 handles, 3 older generations).
            _stages.Append($"{e.EventName.Replace("GC", "")}@{(e.TimeStamp - _stopped).TotalMilliseconds:F1}");
            if (e.EventName.StartsWith("GCMarkWithType", StringComparison.Ordinal) && e.Payload is { Count: > 3 } m) _stages.Append($":{m[2]}={Convert.ToInt64(m[3]) >> 10}KB");
            _stages.Append(' ');
        }
        if (!e.EventName.StartsWith("GCAllocationTick", StringComparison.Ordinal) || e.Payload is not { Count: > 5 } p)
            return;
        bool large = Convert.ToUInt32(p[1]) != 0;
        string type = p[5] as string ?? "?";
        long bytes = Convert.ToInt64(p[3]);
        if (large && p.Count > 8)
        {
            long size = Convert.ToInt64(p[8]);
            string name = $"{type} {size >> 10} KB";
            lock (_gate)
            {
                _sizes ??= [];
                _sizes[name] = _sizes.GetValueOrDefault(name) + size;
            }
        }
        lock (_gate)
        {
            Dictionary<string, long> into = large ? _large ??= [] : _small ??= [];
            into[type] = into.GetValueOrDefault(type) + bytes;
        }
    }

    /// <summary>The biggest types since the last call, small objects and large ones apart.</summary>
    public string Take()
    {
        Dictionary<string, long>? small, large, sizes;
        string pauses;
        lock (_gate)
        {
            (small, large, sizes, pauses) = (_small, _large, _sizes, _pauses);
            _small = _large = _sizes = null;
            _pauses = "";
        }
        return $"small {Text(small, 14)}; large {Text(large, 8)}; by size {Text(sizes, 12)}; pauses of 5 ms and more, waiting for threads to stop + collecting:{pauses}";
    }

    private static string Text(Dictionary<string, long>? d, int n) => d == null ? "none"
        : $"{d.Values.Sum() >> 20} MB: " + string.Join(", ", d.OrderByDescending(x => x.Value).Take(n).Select(x => $"{x.Key} {x.Value / 1048576.0:F1}"));
}
