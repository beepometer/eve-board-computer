using System.Text;

namespace EveBoardComputer.Computer;

/// <summary>How far one log file has been read (and, for chat logs, its channel and listener).</summary>
internal sealed class LogTail
{
    internal long DescribedLength { get; set; }
    public long Offset;
    public string? Channel;
    public string? Listener;
    internal long? CharacterId { get; init; }

    /// <summary>New complete lines since the last read (UTF-16 chat logs or UTF-8 game logs).</summary>
    public static IEnumerable<string> ReadNew(FileInfo file, LogTail tail, Encoding encoding, out bool interrupted, bool skipRewritten)
    {
        file.Refresh();
        interrupted = !file.Exists || file.Length < tail.Offset;
        if (!file.Exists)
            return []; // deleted since the last folder listing; the next listing drops it
        if (file.Length < tail.Offset)
            tail.Offset = skipRewritten ? file.Length : 0; // A replaced combat log may contain hits already counted.
        if (file.Length == tail.Offset)
            return [];
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(tail.Offset, SeekOrigin.Begin);
        var buffer = new byte[file.Length - tail.Offset];
        var read = stream.Read(buffer, 0, buffer.Length);
        if (encoding is UnicodeEncoding && read % 2 == 1)
            read--;
        var text = encoding.GetString(buffer, 0, read);
        var lastNewline = text.LastIndexOf('\n');
        if (lastNewline < 0)
            return [];
        var complete = text[..(lastNewline + 1)];
        tail.Offset += encoding.GetByteCount(complete);
        return complete.Split('\n').Select(l => l.Replace("﻿", "").Trim()).Where(l => l.Length > 0).ToList();
    }
}
