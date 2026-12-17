using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;
using IVRAgent.Voice.Audio;

namespace IVRAgent.Voice.Calls;

public sealed record RecordingResult(string Path, string FileName, double Seconds, long Bytes);

// Records one call as a stereo 16-bit WAV at 8 kHz: the caller on the left, the agent on the right, on ONE timeline,
// so the file sounds like the call and lines up with the transcript.
//
// Both sides arrive as mu-law. The caller's audio is placed by Twilio's own timestamps (milliseconds since the stream
// started). The agent's audio is placed where it is scheduled to play: the session says when (its own clock), and the
// offset between that clock and Twilio's is learned from the caller frames (a frame cannot arrive before it was made, so
// the largest "timestamp minus arrival time" seen is the offset). Audio never overlaps itself: a frame that would start
// before the previous one ended starts where it ended; a frame that starts more than 40 ms after the previous one
// ended leaves silence in between (a lost frame), while smaller differences are just jitter and leave none.
//
// While the call goes on the file is <name>.wav.part, written as the caller's side advances (about every second, up to
// 2 s behind it, so a crash keeps nearly everything; the header is fixed when the store recovers it). Complete() fixes the header and
// renames it to .wav. A write that fails never touches the call: the recorder stops and says why in Failure.
// The disk is never written on the call's own path: the audio is put in place under the lock (memory only) and a background writer
// writes each finished second, so a slow disk can never hold back a frame of the agent's voice.
public sealed class CallRecorder : IDisposable
{
    public const int SampleRate = 8000;
    public const string PartSuffix = ".part";

    private const byte Silence = 0xFF;                       // mu-law zero
    private const int JitterSamples = SampleRate * 40 / 1000;
    private const int FlushSamples = SampleRate;             // write about once a second of audio
    private const int HoldSamples = SampleRate * 2;          // ...but keep the last 2 s back: the agent's audio may land a little behind the caller's
    private const int HeaderBytes = 44;

    private readonly object _gate = new();
    private readonly string _finalPath;
    private readonly string _partPath;
    private FileStream? _file;
    private byte[] _caller = new byte[SampleRate * 4];       // mu-law samples from sample _base on
    private byte[] _agent = new byte[SampleRate * 4];
    private long _base;                                      // samples already written to the file
    private long _callerEnd;                                 // absolute sample where the caller's audio ends
    private long _agentEnd;
    private long? _offsetMs;                                 // Twilio's clock minus the session's clock
    private bool _completed;

    // The finished seconds waiting for the disk, in order, and the one task that writes them (only it touches the file until it has finished)
    private readonly Channel<byte[]> _writes = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly Task _writer;
    private volatile string? _writeFailure;

    public CallRecorder(string finalPath)
    {
        Array.Fill(_caller, Silence);
        Array.Fill(_agent, Silence);
        _finalPath = finalPath;
        _partPath = finalPath + PartSuffix;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(finalPath))!);
        _file = new FileStream(_partPath, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024);
        _file.Write(Header(0));
        _writer = Task.Run(WriteLoopAsync);
    }

    public string FinalPath => _finalPath;
    public string PartPath => _partPath;

    // Why the recording stopped early, or null
    public string? Failure
    {
        get => _failure ?? _writeFailure;
        private set => _failure = value;
    }
    private string? _failure;

    // The agent was stopped at nowMs (the session's clock: a key press or the caller's speech) and Twilio dropped the audio it had queued:
    // what was placed after that moment never played, so it is taken out again (the recording holds what the caller heard)
    public void CutAgent(long nowMs)
    {
        lock (_gate)
        {
            if (_file is null || _completed)
                return;
            var at = Math.Max(_base, (nowMs + (_offsetMs ?? 0)) * SampleRate / 1000);
            if (at >= _agentEnd)
                return;
            var from = (int)(at - _base);
            var to = (int)Math.Min(_agent.Length, _agentEnd - _base);
            if (to > from)
                Array.Fill(_agent, Silence, from, to - from);
            _agentEnd = at;
        }
    }

    // The background writer: each finished second goes to the file. A write that fails stops the recording (the call goes on).
    private async Task WriteLoopAsync()
    {
        await foreach (var block in _writes.Reader.ReadAllAsync())
        {
            if (_writeFailure is not null)
                continue;   // the file is broken: what is left is dropped
            try
            {
                _file!.Write(block, 0, block.Length);
                _file.Flush();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                _writeFailure = ex.Message;
            }
        }
    }

    // Waits until everything handed to the writer is on disk (at the end of the recording; the writer takes no lock, so this cannot deadlock)
    private void DrainWriter()
    {
        _writes.Writer.TryComplete();
        try { _writer.Wait(TimeSpan.FromSeconds(30)); }
        catch (AggregateException) { /* the loop catches its own errors */ }
    }

    // The caller's audio. timestampMs is Twilio's clock for it (null: right after the previous frame), nowMs the session's.
    public void AddCaller(ReadOnlySpan<byte> mulaw, long? timestampMs, long nowMs)
    {
        lock (_gate)
        {
            if (_file is null || _completed || _writeFailure is not null || mulaw.Length == 0)
                return;
            if (timestampMs is { } ts)
                _offsetMs = _offsetMs is { } known ? Math.Max(known, ts - nowMs) : ts - nowMs;

            var wanted = timestampMs is { } at ? at * SampleRate / 1000 : _callerEnd;
            var start = wanted <= _callerEnd + JitterSamples ? _callerEnd : wanted;   // overlap or jitter: straight after the last frame
            Place(ref _caller, start, mulaw);
            _callerEnd = start + mulaw.Length;
            FlushIfDue();
        }
    }

    // The agent's audio, which starts playing at startMs on the session's clock
    public void AddAgent(ReadOnlySpan<byte> mulaw, long startMs)
    {
        lock (_gate)
        {
            if (_file is null || _completed || _writeFailure is not null || mulaw.Length == 0)
                return;
            var wanted = (startMs + (_offsetMs ?? 0)) * SampleRate / 1000;
            var start = wanted <= _agentEnd + JitterSamples ? _agentEnd : wanted;
            Place(ref _agent, start, mulaw);
            _agentEnd = start + mulaw.Length;
        }
    }

    // Writes what is left, fixes the header and renames the file. Null when nothing was recorded (the file is removed).
    public RecordingResult? Complete()
    {
        lock (_gate)
        {
            if (_completed)
                return null;
            _completed = true;
            if (_file is null)
                return null;

            QueueSamples(Math.Max(_callerEnd, _agentEnd) - _base);
            DrainWriter();   // everything is on disk before the header is fixed
            if (_writeFailure is not null)
            {
                Fail(new IOException(_writeFailure));
                return null;
            }
            try
            {
                var samples = _base;
                if (samples == 0)
                {
                    _file.Dispose();
                    _file = null;
                    File.Delete(_partPath);
                    return null;
                }

                _file.Flush();
                _file.Position = 0;
                _file.Write(Header(samples * 4));
                _file.Dispose();
                _file = null;
                File.Move(_partPath, _finalPath, overwrite: true);
                return new RecordingResult(_finalPath, Path.GetFileName(_finalPath), Math.Round((double)samples / SampleRate, 1), HeaderBytes + samples * 4);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Fail(ex);
                return null;
            }
        }
    }

    // The 44-byte header of a stereo 16-bit 8 kHz PCM file holding dataBytes of audio
    public static byte[] Header(long dataBytes)
    {
        var header = new byte[HeaderBytes];
        var span = header.AsSpan();
        Encoding.ASCII.GetBytes("RIFF", span[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..8], (uint)(36 + dataBytes));
        Encoding.ASCII.GetBytes("WAVE", span[8..12]);
        Encoding.ASCII.GetBytes("fmt ", span[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..20], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..22], 1);                      // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..24], 2);                      // stereo
        BinaryPrimitives.WriteInt32LittleEndian(span[24..28], SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..32], SampleRate * 4);          // bytes per second
        BinaryPrimitives.WriteUInt16LittleEndian(span[32..34], 4);                      // bytes per frame
        BinaryPrimitives.WriteUInt16LittleEndian(span[34..36], 16);
        Encoding.ASCII.GetBytes("data", span[36..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[40..44], (uint)dataBytes);
        return header;
    }

    // Fixes the header of a .part file left by a crash (its length says how much audio it holds); returns the seconds
    public static double Recover(string partPath, string finalPath)
    {
        var length = new FileInfo(partPath).Length;
        var dataBytes = Math.Max(0, length - HeaderBytes) / 4 * 4;
        if (dataBytes == 0)
        {
            File.Delete(partPath);
            return 0;
        }
        using (var file = new FileStream(partPath, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            file.SetLength(HeaderBytes + dataBytes);
            file.Write(Header(dataBytes));
        }
        File.Move(partPath, finalPath, overwrite: true);
        return Math.Round((double)dataBytes / 4 / SampleRate, 1);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            DrainWriter();      // what was handed to the writer is still written
            _file?.Dispose();   // a recording that was never completed stays as .part for the store to recover
            _file = null;
        }
    }

    // ── the two buffers ───────────────────────────────────────────────────────

    private void Place(ref byte[] buffer, long absoluteStart, ReadOnlySpan<byte> mulaw)
    {
        var from = absoluteStart - _base;
        if (from < 0)   // the part of the file it belongs to is already written: keep what still fits
        {
            if (-from >= mulaw.Length)
                return;
            mulaw = mulaw[(int)-from..];
            from = 0;
        }
        Grow(ref buffer, from + mulaw.Length);
        mulaw.CopyTo(buffer.AsSpan((int)from));
    }

    // A buffer holds silence wherever nothing was placed
    private static void Grow(ref byte[] buffer, long needed)
    {
        if (needed <= buffer.Length)
            return;
        var bigger = new byte[Math.Max(needed, buffer.Length * 2L)];
        Array.Fill(bigger, Silence);
        Array.Copy(buffer, bigger, buffer.Length);
        buffer = bigger;
    }

    private void FlushIfDue()
    {
        var ready = _callerEnd - HoldSamples - _base;   // the caller's side is the clock; the agent's audio near it is not final yet
        if (ready >= FlushSamples)
            QueueSamples(ready);
    }

    // Interleaves the next count samples of both sides, hands them to the writer and drops them from the buffers (memory only: the writer does the disk)
    private void QueueSamples(long count)
    {
        if (_file is null || count <= 0)
            return;
        Grow(ref _caller, count);   // one side may be shorter than the other
        Grow(ref _agent, count);
        var block = new byte[count * 4];
        for (var i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(block.AsSpan(4 * i), MuLaw.Decode(_caller[i]));
            BinaryPrimitives.WriteInt16LittleEndian(block.AsSpan(4 * i + 2), MuLaw.Decode(_agent[i]));
        }
        _writes.Writer.TryWrite(block);

        Drop(_caller, count);
        Drop(_agent, count);
        _base += count;
    }

    private static void Drop(byte[] buffer, long count)
    {
        var n = (int)Math.Min(count, buffer.Length);
        Array.Copy(buffer, n, buffer, 0, buffer.Length - n);
        Array.Fill(buffer, Silence, buffer.Length - n, n);
    }

    private void Fail(Exception ex)
    {
        Failure ??= ex.Message;
        _file?.Dispose();
        _file = null;
    }
}
