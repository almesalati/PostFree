using System.Globalization;
using System.Text;

namespace PostFree.Core.Http;

/// <summary>One dispatched server-sent event. <see cref="Type"/> is "message" when the stream named none; <see cref="Id"/> is the
/// stream's last event ID at dispatch (empty when the server never sent one), as <c>MessageEvent.lastEventId</c>.</summary>
public sealed record SseEvent(DateTimeOffset Timestamp, string Type, string Id, string Data);

/// <summary>
/// Incremental <c>text/event-stream</c> parser, per the HTML spec ("Server-sent events", interpreting an event stream): UTF-8 with
/// one optional leading BOM, lines ended by CRLF, LF or CR (also split across chunks), <c>:</c> comments, <c>data</c> lines joined
/// with LF, <c>event</c>, <c>id</c> (ignored when it contains NUL), <c>retry</c> (ASCII digits only), unknown fields ignored, and
/// an event at the end of a stream without its blank line discarded. Feed it chunks as they arrive; one instance per session
/// (<see cref="Reset"/> between connections keeps <see cref="LastEventId"/> and <see cref="Retry"/>). Not thread-safe.
/// </summary>
public sealed class SseParser
{
    readonly Decoder _decoder = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetDecoder();
    readonly char[] _chars = new char[8 * 1024];
    readonly StringBuilder _data = new();
    char[] _line = new char[256]; // only for a line split across chunks; a line within one chunk is parsed in place
    int _lineLength;
    bool _started, _skipLf;
    string? _eventType;
    string _idBuffer = "";

    /// <summary>The last event ID: sent as Last-Event-ID when reconnecting.</summary>
    public string LastEventId { get; private set; } = "";

    /// <summary>The reconnection time the server asked for (ms), or null.</summary>
    public int? Retry { get; private set; }

    /// <summary>Parses <paramref name="bytes"/> and appends the events it completes to <paramref name="events"/>.</summary>
    public void Feed(ReadOnlySpan<byte> bytes, List<SseEvent> events)
    {
        while (!bytes.IsEmpty)
        {
            _decoder.Convert(bytes, _chars, flush: false, out var used, out var produced, out _);
            Feed(_chars.AsSpan(0, produced), events);
            bytes = bytes[used..];
        }
    }

    /// <inheritdoc cref="Feed(ReadOnlySpan{byte}, List{SseEvent})"/>
    public void Feed(ReadOnlySpan<char> text, List<SseEvent> events)
    {
        if (!_started && !text.IsEmpty)
        {
            _started = true;
            if (text[0] == '﻿') text = text[1..];
        }
        while (!text.IsEmpty)
        {
            if (_skipLf)
            {
                _skipLf = false;
                if (text[0] == '\n')
                {
                    text = text[1..];
                    continue;
                }
            }
            var end = text.IndexOfAny('\r', '\n');
            if (end < 0)
            {
                Append(text);
                return;
            }
            if (_lineLength == 0) Line(text[..end], events);
            else
            {
                Append(text[..end]);
                Line(_line.AsSpan(0, _lineLength), events);
            }
            _lineLength = 0;
            _skipLf = text[end] == '\r';
            text = text[(end + 1)..];
        }
    }

    /// <summary>A new connection: drops the partial line and event (the end of a stream discards them) and expects a new BOM.</summary>
    public void Reset()
    {
        _decoder.Reset();
        (_lineLength, _started, _skipLf, _eventType, _idBuffer) = (0, false, false, null, LastEventId);
        _data.Clear();
    }

    void Append(ReadOnlySpan<char> part)
    {
        if (_lineLength + part.Length > _line.Length) Array.Resize(ref _line, Math.Max(_line.Length * 2, _lineLength + part.Length));
        part.CopyTo(_line.AsSpan(_lineLength));
        _lineLength += part.Length;
    }

    void Line(ReadOnlySpan<char> line, List<SseEvent> events)
    {
        if (line.IsEmpty)
        {
            Dispatch(events);
            return;
        }
        if (line[0] == ':') return; // comment (keep-alive)
        var colon = line.IndexOf(':');
        var field = colon < 0 ? line : line[..colon];
        var value = colon < 0 ? default : line[(colon + 1)..];
        if (value.StartsWith(' ')) value = value[1..];
        switch (field)
        {
            case "data":
                _data.Append(value).Append('\n');
                break;
            case "event":
                _eventType = value.ToString();
                break;
            case "id" when !value.Contains('\0'):
                if (!value.SequenceEqual(_idBuffer)) _idBuffer = value.ToString();
                break;
            case "retry" when !value.IsEmpty && !value.ContainsAnyExceptInRange('0', '9'):
                Retry = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var ms) ? ms : int.MaxValue;
                break;
        }
    }

    void Dispatch(List<SseEvent> events)
    {
        LastEventId = _idBuffer; // even for an event without data
        if (_data.Length == 0)
        {
            _eventType = null;
            return;
        }
        _data.Length--; // the last LF
        events.Add(new SseEvent(DateTimeOffset.Now, _eventType is { Length: > 0 } type ? type : "message", LastEventId, _data.ToString()));
        _data.Clear();
        _eventType = null;
    }
}
