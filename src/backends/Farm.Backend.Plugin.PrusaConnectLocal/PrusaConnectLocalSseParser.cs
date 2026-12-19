using System.Runtime.CompilerServices;
using System.Text;

namespace Farm.Backend.Plugin.PrusaConnectLocal;

/// <summary>A dispatched server-sent event.</summary>
/// <param name="EventType">The event type (<c>message</c> when unspecified).</param>
/// <param name="Data">The event data, with multiple <c>data:</c> lines joined by <c>\n</c>.</param>
/// <param name="Id">The last event id in effect when the event was dispatched.</param>
internal sealed record PrusaConnectLocalSseEvent(string EventType, string Data, string? Id);

/// <summary>Raised when the event stream violates the parser's size bounds.</summary>
public sealed class PrusaConnectLocalSseException : Exception
{
    /// <summary>Creates the exception.</summary>
    public PrusaConnectLocalSseException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">The message.</param>
    public PrusaConnectLocalSseException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and inner exception.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The inner exception.</param>
    public PrusaConnectLocalSseException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Incremental, bounded parser for a <c>text/event-stream</c> body.
/// </summary>
/// <remarks>
/// Follows the WHATWG event-stream rules for <c>event</c>, <c>data</c>, <c>id</c>, <c>retry</c>
/// and comment lines. Lines and accumulated event data are size-bounded so a misbehaving or
/// hostile server cannot exhaust memory; exceeding a bound aborts the stream.
/// </remarks>
internal sealed class PrusaConnectLocalSseParser
{
    /// <summary>Default maximum bytes in a single line.</summary>
    public const int DefaultMaxLineBytes = 64 * 1024;

    /// <summary>Default maximum characters of data accumulated for one event.</summary>
    public const int DefaultMaxEventChars = 256 * 1024;

    private readonly int _maxLineBytes;
    private readonly int _maxEventChars;
    private readonly StringBuilder _data = new();
    private string? _eventType;
    private bool _hasData;

    /// <summary>Creates a parser with the given bounds.</summary>
    /// <param name="maxLineBytes">Maximum bytes in one line.</param>
    /// <param name="maxEventChars">Maximum characters of data in one event.</param>
    public PrusaConnectLocalSseParser(int maxLineBytes = DefaultMaxLineBytes, int maxEventChars = DefaultMaxEventChars)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLineBytes, 16);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEventChars, 16);
        _maxLineBytes = maxLineBytes;
        _maxEventChars = maxEventChars;
    }

    /// <summary>The last event id received (persists across events, as the spec requires).</summary>
    public string? LastEventId { get; private set; }

    /// <summary>The most recent reconnection delay requested by the server.</summary>
    public TimeSpan? Retry { get; private set; }

    /// <summary>
    /// Processes one line (without its terminator).
    /// </summary>
    /// <param name="line">The line.</param>
    /// <returns>An event when the line is blank and completes one; otherwise <c>null</c>.</returns>
    public PrusaConnectLocalSseEvent? ProcessLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.Length == 0)
        {
            return Dispatch();
        }

        if (line[0] == ':')
        {
            return null;
        }

        int colon = line.IndexOf(':', StringComparison.Ordinal);
        string field = colon < 0 ? line : line[..colon];
        string value = colon < 0 ? string.Empty : line[(colon + 1)..];
        if (value.StartsWith(' '))
        {
            value = value[1..];
        }

        switch (field)
        {
            case "event":
                _eventType = value;
                break;
            case "data":
                if (_data.Length + value.Length + 1 > _maxEventChars)
                {
                    throw new PrusaConnectLocalSseException("Event data exceeds the configured limit.");
                }

                _data.Append(value).Append('\n');
                _hasData = true;
                break;
            case "id":
                if (!value.Contains('\0', StringComparison.Ordinal))
                {
                    LastEventId = value;
                }

                break;
            case "retry":
                if (value.Length > 0 && value.All(char.IsAsciiDigit) && int.TryParse(value, out int ms))
                {
                    Retry = TimeSpan.FromMilliseconds(ms);
                }

                break;
            default:
                break;
        }

        return null;
    }

    /// <summary>
    /// Reads events from a stream until it ends or the token is cancelled.
    /// </summary>
    /// <param name="stream">The response body.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The dispatched events.</returns>
    public IAsyncEnumerable<PrusaConnectLocalSseEvent> ReadEventsAsync(Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return ReadEventsCoreAsync(stream, ct);
    }

    private async IAsyncEnumerable<PrusaConnectLocalSseEvent> ReadEventsCoreAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken ct)
    {
        byte[] chunk = new byte[8192];
        byte[] line = new byte[Math.Min(_maxLineBytes, 8192)];
        int lineLength = 0;
        bool skipNextLf = false;
        bool firstLine = true;

        while (true)
        {
            int read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0)
            {
                yield break;
            }

            for (int i = 0; i < read; i++)
            {
                byte b = chunk[i];
                if (skipNextLf)
                {
                    skipNextLf = false;
                    if (b == (byte)'\n')
                    {
                        continue;
                    }
                }

                if (b is (byte)'\n' or (byte)'\r')
                {
                    skipNextLf = b == (byte)'\r';
                    string text = Encoding.UTF8.GetString(line, 0, lineLength);
                    lineLength = 0;
                    if (firstLine)
                    {
                        firstLine = false;
                        text = text.TrimStart('\uFEFF');
                    }

                    PrusaConnectLocalSseEvent? evt = ProcessLine(text);
                    if (evt is not null)
                    {
                        yield return evt;
                    }

                    continue;
                }

                if (lineLength >= _maxLineBytes)
                {
                    throw new PrusaConnectLocalSseException("Event stream line exceeds the configured limit.");
                }

                if (lineLength == line.Length)
                {
                    Array.Resize(ref line, Math.Min(_maxLineBytes, line.Length * 2));
                }

                line[lineLength++] = b;
            }
        }
    }

    private PrusaConnectLocalSseEvent? Dispatch()
    {
        string? type = _eventType;
        _eventType = null;
        if (!_hasData)
        {
            _data.Clear();
            return null;
        }

        string data = _data.ToString(0, _data.Length - 1);
        _data.Clear();
        _hasData = false;
        return new PrusaConnectLocalSseEvent(string.IsNullOrEmpty(type) ? "message" : type, data, LastEventId);
    }
}
