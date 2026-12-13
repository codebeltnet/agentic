using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agentic.Evals;

/// <summary>
/// Counting and sentinel-relaying stream wrapper that forwards every byte faithfully to its inner evidence stream
/// while tracking live activity counts and extracting <c>@@AGENTIC-PROGRESS@@</c> lines for parent relay.
/// </summary>
public sealed class RunnerActivityStream : Stream
{
    public const string SentinelToken = "@@AGENTIC-PROGRESS@@";
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly Stream _inner;
    private readonly bool _classifyProgress;
    private readonly StringBuilder _lineBuffer = new();
    private readonly Lock _lineLock = new();
    private readonly ConcurrentQueue<string> _relay = new();

    private long _totalBytes;
    private long _realBytes;
    private long _realEvents;
    private long _progressEvents;
    private long _firstTicks;
    private long _lastRealTicks;

    public RunnerActivityStream(Stream inner, bool classifyProgress)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _classifyProgress = classifyProgress;
    }

    public long TotalBytes => Interlocked.Read(ref _totalBytes);
    public long RealBytes => Interlocked.Read(ref _realBytes);
    public long RealEvents => Interlocked.Read(ref _realEvents);
    public long ProgressEvents => Interlocked.Read(ref _progressEvents);
    public long FirstActivityTicks => Interlocked.Read(ref _firstTicks);
    public long LastRealActivityTicks => Interlocked.Read(ref _lastRealTicks);

    public bool TryDequeueRelay(out string? line) => _relay.TryDequeue(out line);

    private void Observe(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length <= 0)
        {
            return;
        }

        Interlocked.Add(ref _totalBytes, buffer.Length);
        Interlocked.CompareExchange(ref _firstTicks, DateTime.UtcNow.Ticks, 0);
        var text = Utf8.GetString(buffer);
        lock (_lineLock)
        {
            _lineBuffer.Append(text);
            while (IndexOfNewline(_lineBuffer, out var newlineLength) is var index and >= 0)
            {
                var line = _lineBuffer.ToString(0, index);
                _lineBuffer.Remove(0, index + newlineLength);
                ClassifyLine(line);
            }
        }
    }

    private void ClassifyLine(string line)
    {
        var trimmed = line.TrimStart();
        if (_classifyProgress && trimmed.StartsWith(SentinelToken, StringComparison.Ordinal))
        {
            var payload = trimmed[SentinelToken.Length..].TrimStart();
            _relay.Enqueue(payload);
            Interlocked.Increment(ref _progressEvents);
            return;
        }

        if (line.Length == 0)
        {
            return;
        }

        Interlocked.Add(ref _realBytes, Utf8.GetByteCount(line));
        Interlocked.Increment(ref _realEvents);
        Interlocked.Exchange(ref _lastRealTicks, DateTime.UtcNow.Ticks);
    }

    private static int IndexOfNewline(StringBuilder builder, out int newlineLength)
    {
        for (var i = 0; i < builder.Length; i++)
        {
            var c = builder[i];
            if (c == '\n')
            {
                newlineLength = 1;
                return i;
            }

            if (c == '\r')
            {
                newlineLength = i + 1 < builder.Length && builder[i + 1] == '\n' ? 2 : 1;
                return i;
            }
        }

        newlineLength = 0;
        return -1;
    }

    public void FinalizeActivity()
    {
        lock (_lineLock)
        {
            if (_lineBuffer.Length > 0)
            {
                var line = _lineBuffer.ToString();
                _lineBuffer.Clear();
                ClassifyLine(line);
            }
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        _inner.Write(buffer, offset, count);
        _inner.Flush();
        Observe(buffer.AsSpan(offset, count));
    }

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        await _inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        await _inner.FlushAsync(cancellationToken).ConfigureAwait(false);
        Observe(buffer.AsSpan(offset, count));
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        await _inner.FlushAsync(cancellationToken).ConfigureAwait(false);
        Observe(buffer.Span);
    }

    public override void Flush() => _inner.Flush();
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => Interlocked.Read(ref _totalBytes);
    public override long Position
    {
        get => Interlocked.Read(ref _totalBytes);
        set => throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

internal enum RunnerProgressChannel
{
    Operator,
    Relayable,
}

internal sealed record RunnerModelProgressContext(
    bool Enabled,
    string Runner,
    string Worker = "",
    string Phase = "model-cli",
    RunnerProgressChannel Channel = RunnerProgressChannel.Relayable,
    string LogPath = "",
    double? HeartbeatSeconds = null);

/// <summary>
/// Shared live-observability primitives for every eval runner (ports <c>tooling/eval-runners/runner-progress.ps1</c>).
/// Writes only to STDERR and optional JSONL log; never contaminates STDOUT or emits secrets/model content.
/// </summary>
internal static class RunnerProgress
{
    private static readonly Lock LogGate = new();

    public const string Sentinel = RunnerActivityStream.SentinelToken;

    public static readonly string[] States =
    [
        "queued", "preflight", "starting", "running", "active", "idle",
        "completing", "completed", "failed", "timed-out", "terminating", "terminated",
    ];

    private static readonly string[] SafeEventFields =
    [
        "runner", "worker", "eval", "configuration", "pid", "state", "phase",
        "elapsed", "elapsedSeconds", "timeoutRemaining", "timeoutRemainingSeconds",
        "lastActivity", "lastActivitySeconds", "stdoutEvents", "stderrEvents",
        "stdoutBytes", "stderrBytes", "turn", "exitCode", "terminationRequested",
        "outputDrainCompleted", "terminationObserved", "origin", "detail",
    ];

    private static readonly string[] RenderedMetricFields =
    [
        "pid", "elapsed", "timeoutRemaining", "lastActivity", "phase", "turn",
        "stdoutEvents", "stderrEvents", "stdoutBytes", "stderrBytes", "exitCode",
    ];

    public static double GetHeartbeatIntervalSeconds()
    {
        var raw = Environment.GetEnvironmentVariable("AGENTIC_RUNNER_HEARTBEAT_SECONDS");
        if (!string.IsNullOrWhiteSpace(raw)
            && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0)
        {
            return Math.Max(0.05, parsed);
        }

        return 15.0;
    }

    public static string FormatElapsed(double seconds)
    {
        if (seconds < 0)
        {
            seconds = 0;
        }

        var span = TimeSpan.FromSeconds(seconds);
        var totalHours = (int)Math.Floor(span.TotalHours);
        return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}", totalHours, span.Minutes, span.Seconds);
    }

    public static double? GetActivityAgeSeconds(RunnerActivityStream? stream)
    {
        if (stream is null)
        {
            return null;
        }

        var ticks = stream.LastRealActivityTicks;
        if (ticks <= 0)
        {
            return null;
        }

        return Math.Max(0, (DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc)).TotalSeconds);
    }

    public static JsonObject CreateEvent(IReadOnlyDictionary<string, object?> fields)
    {
        var ev = new JsonObject { ["ts"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) };
        foreach (var name in SafeEventFields)
        {
            if (!fields.TryGetValue(name, out var value) || value is null)
            {
                continue;
            }

            if (value is string s && s.Length == 0)
            {
                continue;
            }

            ev[name] = ToJsonNode(value);
        }

        return ev;
    }

    public static string FormatOperatorText(IReadOnlyDictionary<string, object?> fields)
    {
        var parts = new List<string>();
        if (TryGetString(fields, "runner", out var runner))
        {
            parts.Add($"[{runner}]");
        }

        if (TryGetString(fields, "worker", out var worker))
        {
            parts.Add($"[{worker}]");
        }

        if (TryGetString(fields, "origin", out var origin) && origin == "relay")
        {
            parts.Add("(relay)");
        }

        if (TryGetString(fields, "state", out var state))
        {
            parts.Add(state);
        }

        foreach (var name in RenderedMetricFields)
        {
            if (fields.TryGetValue(name, out var val) && val is not null)
            {
                var text = Convert.ToString(val, CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    parts.Add($"{name}={text}");
                }
            }
        }

        if (fields.TryGetValue("terminationRequested", out var tr) && tr is bool trb && trb)
        {
            parts.Add("terminationRequested=true");
        }

        if (fields.TryGetValue("terminationObserved", out var to) && to is bool tob)
        {
            parts.Add($"terminationObserved={(tob ? "true" : "false")}");
        }

        if (fields.TryGetValue("outputDrainCompleted", out var od) && od is bool odb)
        {
            parts.Add($"outputDrainCompleted={(odb ? "true" : "false")}");
        }

        if (TryGetString(fields, "detail", out var detail))
        {
            parts.Add($"- {detail}");
        }

        return string.Join(' ', parts);
    }

    public static void Write(
        IReadOnlyDictionary<string, object?> fields,
        string? logPath = null,
        RunnerProgressChannel channel = RunnerProgressChannel.Operator,
        bool logOnly = false,
        TextWriter? stderrWriter = null)
    {
        var ev = CreateEvent(fields);
        if (!logOnly)
        {
            try
            {
                if (channel == RunnerProgressChannel.Relayable)
                {
                    var compact = ev.ToJsonString(EvalPaths.CompactJson);
                    var line = $"{Sentinel} {compact}\n";
                    if (stderrWriter is not null)
                    {
                        stderrWriter.Write(line);
                        stderrWriter.Flush();
                    }
                    else
                    {
                        var bytes = EvalPaths.Utf8NoBom.GetBytes(line);
                        using var stderr = Console.OpenStandardError();
                        stderr.Write(bytes, 0, bytes.Length);
                        stderr.Flush();
                    }
                }
                else
                {
                    var text = FormatOperatorText(fields);
                    (stderrWriter ?? Console.Error).WriteLine(text);
                }
            }
            catch
            {
                // Observability must never break execution.
            }
        }

        if (!string.IsNullOrWhiteSpace(logPath))
        {
            try
            {
                var dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var json = ev.ToJsonString(EvalPaths.CompactJson);
                // Concurrent children report through the same parent. A competing append
                // can otherwise lose a terminal event to a sharing violation on Windows.
                lock (LogGate)
                {
                    File.AppendAllText(logPath, json + Environment.NewLine, EvalPaths.Utf8NoBom);
                }
            }
            catch
            {
                // Observability must never break execution.
            }
        }
    }

    public static Dictionary<string, object?>? ParseRelayPayload(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(payload) is not JsonObject obj)
            {
                return null;
            }

            var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var kv in obj)
            {
                if (kv.Key == "ts")
                {
                    continue;
                }

                fields[kv.Key] = UnwrapJsonNode(kv.Value);
            }

            return fields;
        }
        catch
        {
            return null;
        }
    }

    public static RunnerModelProgressContext? GetModelProgressContext(string runner, string phase = "model-cli")
    {
        var flag = Environment.GetEnvironmentVariable("AGENTIC_RUNNER_PROGRESS")?.Trim().ToLowerInvariant();
        if (flag is not ("1" or "true" or "yes" or "on"))
        {
            return null;
        }

        return new RunnerModelProgressContext(Enabled: true, Runner: runner, Phase: phase, Channel: RunnerProgressChannel.Relayable);
    }

    private static bool TryGetString(IReadOnlyDictionary<string, object?> fields, string key, out string value)
    {
        if (fields.TryGetValue(key, out var raw) && raw is not null)
        {
            var s = Convert.ToString(raw, CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(s))
            {
                value = s;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static JsonNode? ToJsonNode(object value) => value switch
    {
        JsonNode node => node.DeepClone(),
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        double d => JsonValue.Create(d),
        decimal m => JsonValue.Create(m),
        _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture)),
    };

    private static object? UnwrapJsonNode(JsonNode? node)
    {
        if (node is not JsonValue val)
        {
            return node;
        }

        if (val.TryGetValue<bool>(out var b)) return b;
        if (val.TryGetValue<int>(out var i)) return i;
        if (val.TryGetValue<long>(out var l)) return l;
        if (val.TryGetValue<double>(out var d)) return d;
        if (val.TryGetValue<string>(out var s)) return s;
        return val.ToJsonString();
    }
}
