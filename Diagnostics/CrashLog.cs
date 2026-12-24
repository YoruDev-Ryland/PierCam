using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PierCam.Diagnostics;

/// <summary>
/// The app's one log file, written so that it can never become the problem.
///
/// Two things went wrong with a plain append. A fault that repeats - WPF failing to lay out the
/// same text ten times a second, say - wrote its whole stack trace every time, and nothing ever
/// removed anything, so a morning of one fault left a file of several gigabytes on a machine
/// nobody is sitting at. So: a repeat of an entry already written is counted rather than
/// written, and reported as one line every few minutes; and the file has a ceiling, past which
/// the oldest part is dropped. A file that is already oversized - from a version before this -
/// is cut down the same way the first time it is touched.
///
/// Nothing here throws. A log that cannot be written is a lost line, never a second failure.
/// </summary>
public sealed class CrashLog
{
    /// <summary>Past this the file is cut back to <see cref="KeepBytes"/>.</summary>
    public const long DefaultMaxBytes = 5L * 1024 * 1024;
    /// <summary>What survives a trim: the newest entries, which are the ones worth reading.</summary>
    public const long DefaultKeepBytes = 1L * 1024 * 1024;

    private static readonly TimeSpan DefaultSummaryEvery = TimeSpan.FromMinutes(10);
    /// <summary>After this long without a repeat, the next occurrence is news again and is written in full.</summary>
    private static readonly TimeSpan DefaultQuietGap = TimeSpan.FromHours(1);
    private const int MaxTracked = 256;

    private readonly string _path;
    private readonly long _maxBytes;
    private readonly long _keepBytes;
    private readonly TimeSpan _summaryEvery;
    private readonly TimeSpan _quietGap;
    private readonly Func<DateTime> _now;
    private readonly object _gate = new();
    private readonly Dictionary<string, Repeat> _repeats = new();

    private sealed class Repeat
    {
        public string Source = "";
        public string Headline = "";
        public DateTime FullAt;         // when the full entry was written
        public DateTime LastWritten;    // the full entry or the latest summary line
        public DateTime LastSeen;
        public long Suppressed;         // occurrences not yet reported
    }

    public CrashLog(string path, long maxBytes = DefaultMaxBytes, long keepBytes = DefaultKeepBytes,
        TimeSpan? summaryEvery = null, TimeSpan? quietGap = null, Func<DateTime>? now = null)
    {
        _path = path;
        _maxBytes = Math.Max(1024, maxBytes);
        _keepBytes = Math.Clamp(keepBytes, 0, _maxBytes / 2);
        _summaryEvery = summaryEvery ?? DefaultSummaryEvery;
        _quietGap = quietGap ?? DefaultQuietGap;
        _now = now ?? (() => DateTime.Now);
    }

    public string Path => _path;

    /// <summary>Something that went wrong. The first occurrence is written whole; repeats are counted.</summary>
    public void Error(Exception? ex, string source)
    {
        if (ex is null) return;
        try
        {
            var now = _now();
            var text = ex.ToString();
            var key = source + "|" + Signature(text);
            lock (_gate)
            {
                FlushDue(now, force: false);

                if (_repeats.TryGetValue(key, out var r) && now - r.LastSeen < _quietGap)
                {
                    r.LastSeen = now;
                    r.Suppressed++;
                    if (now - r.LastWritten >= _summaryEvery) WriteSummary(r, now);
                    return;
                }

                if (_repeats.Count >= MaxTracked) { FlushDue(now, force: true); _repeats.Clear(); }
                _repeats[key] = new Repeat
                {
                    Source = source, Headline = FirstLine(text),
                    FullAt = now, LastWritten = now, LastSeen = now
                };
                Append($"[{Stamp(now)}] {source}: {text}{Environment.NewLine}{Environment.NewLine}");
            }
        }
        catch (Exception) { }
    }

    /// <summary>Something that happened rather than something that went wrong. Always written.</summary>
    public void Note(string message, string source)
    {
        try
        {
            var now = _now();
            lock (_gate)
            {
                FlushDue(now, force: false);
                Append($"[{Stamp(now)}] {source}: {message}{Environment.NewLine}");
            }
        }
        catch (Exception) { }
    }

    /// <summary>Writes out any repeats still only counted. Call on the way out.</summary>
    public void Flush()
    {
        try { lock (_gate) FlushDue(_now(), force: true); }
        catch (Exception) { }
    }

    /// <summary>Cuts an oversized file down to its newest part. Safe to call at any time.</summary>
    public void TrimIfOversized()
    {
        try { lock (_gate) Trim(_now()); }
        catch (Exception) { }
    }

    // ───────────────────────────── internals (all under _gate) ─────────────────────────────

    private void FlushDue(DateTime now, bool force)
    {
        foreach (var r in _repeats.Values)
            if (r.Suppressed > 0 && (force || now - r.LastWritten >= _summaryEvery))
                WriteSummary(r, now);
    }

    private void WriteSummary(Repeat r, DateTime now)
    {
        var since = r.LastWritten;
        var n = r.Suppressed;
        r.Suppressed = 0;
        r.LastWritten = now;
        Append($"[{Stamp(now)}] {r.Source}: repeated {n:N0} more time{(n == 1 ? "" : "s")} since {since:HH:mm:ss} " +
               $"- {r.Headline} (full trace at {Stamp(r.FullAt)}){Environment.NewLine}");
    }

    private void Append(string text)
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            Trim(_now());
            File.AppendAllText(_path, text, Utf8);
        }
        catch (Exception) { }
    }

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// In place, so it needs no spare disk - the oversized file may well be why the disk is full -
    /// and only the kept tail is ever read, so an 11 GB file costs the same as a 6 MB one.
    /// </summary>
    private void Trim(DateTime now)
    {
        try
        {
            var info = new FileInfo(_path);
            if (!info.Exists || info.Length <= _maxBytes) return;
            var was = info.Length;

            using var fs = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            var keep = (int)Math.Min(_keepBytes, fs.Length);
            var tail = new byte[keep];
            fs.Seek(-keep, SeekOrigin.End);
            var read = 0;
            while (read < keep)
            {
                var got = fs.Read(tail, read, keep - read);
                if (got <= 0) break;
                read += got;
            }

            // Start the kept part at the beginning of an entry ("\n[") where there is one, else
            // at the beginning of a line, so it never opens mid-trace or mid-character.
            var start = read;
            for (var i = 0; i + 1 < read; i++)
                if (tail[i] == (byte)'\n' && tail[i + 1] == (byte)'[') { start = i + 1; break; }
            if (start == read)
                for (var i = 0; i < read; i++)
                    if (tail[i] == (byte)'\n') { start = i + 1; break; }

            var header = Utf8.GetBytes(
                $"[{Stamp(now)}] PierCam: this log had grown to {Megabytes(was)}; older entries were removed to keep it small.{Environment.NewLine}{Environment.NewLine}");
            fs.SetLength(0);
            fs.Seek(0, SeekOrigin.Begin);
            fs.Write(header, 0, header.Length);
            if (start < read) fs.Write(tail, start, read - start);
        }
        catch (Exception) { }
    }

    private static string Megabytes(long bytes) =>
        bytes >= 1024L * 1024 * 1024
            ? $"{bytes / (1024.0 * 1024 * 1024):0.#} GB"
            : $"{bytes / (1024.0 * 1024):0.#} MB";

    private static string Stamp(DateTime t) => t.ToString("yyyy-MM-dd HH:mm:ss");

    private static string FirstLine(string text)
    {
        var end = text.IndexOfAny(new[] { '\r', '\n' });
        var line = end < 0 ? text : text[..end];
        return line.Length > 300 ? line[..300] : line;
    }

    /// <summary>
    /// What makes two failures "the same": the exception and its message, and where it was thrown.
    /// The rest of the trace is left out on purpose - one fault reached through forty different
    /// layout paths is still one fault.
    /// </summary>
    private static string Signature(string text)
    {
        var sb = new StringBuilder();
        var lines = 0;
        var frames = 0;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var isFrame = line.StartsWith("   at ", StringComparison.Ordinal);
            if (lines == 0 || (isFrame && frames < 2))
            {
                sb.Append(line).Append('\n');
                if (isFrame) frames++;
            }
            lines++;
            if (frames >= 2) break;
        }
        return sb.ToString();
    }
}
