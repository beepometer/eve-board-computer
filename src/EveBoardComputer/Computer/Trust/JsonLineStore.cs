using System.Text;
using System.Text.Json;

namespace EveBoardComputer.Computer;

/// <summary>
/// A short history as JSON lines in the data folder (debriefs.jsonl, autopsies.jsonl): the last
/// <see cref="Keep"/> entries, read back at start, rewritten whole when an entry changes (a debrief
/// whose calls were settled later). Best effort like the event journal; null folder: memory only.
/// </summary>
public sealed class JsonLineStore<T> where T : class
{
    private readonly string? _path;
    private readonly Func<T, string> _id;
    private readonly object _lock = new();
    private readonly List<T> _items = [];
    private readonly List<T> _waiting = [];
    private bool _loaded;
    private bool _needsRewrite;

    public int Keep { get; }

    public JsonLineStore(string? folder, string fileName, Func<T, string> id, int keep = 200)
    {
        _path = folder is null ? null : Path.Combine(folder, fileName);
        _id = id;
        Keep = keep;
    }

    public string? FilePath => _path;

    /// <summary>Oldest first.</summary>
    public List<T> All()
    {
        lock (_lock)
        {
            Recover(persist: false);
            return _items.ToList();
        }
    }

    public T? Find(string id)
    {
        lock (_lock)
        {
            Recover(persist: false);
            return _items.LastOrDefault(x => _id(x) == id);
        }
    }

    /// <summary>Add, or replace the entry with the same ID (then the file is rewritten).</summary>
    public void Put(T item)
    {
        lock (_lock)
        {
            if (!Recover())
            {
                _waiting.Add(item);
                return;
            }
            var i = _items.FindIndex(x => _id(x) == _id(item));
            if (i >= 0)
            {
                _items[i] = item;
                _needsRewrite = !Rewrite();
                return;
            }
            _items.Add(item);
            if (_items.Count > Keep)
            {
                _items.RemoveRange(0, _items.Count - Keep);
                _needsRewrite = !Rewrite();
            }
            else
                _needsRewrite = !(_needsRewrite ? Rewrite() : Append(item));
        }
    }

    internal void UpdateAll(Func<T, T> update)
    {
        lock (_lock)
        {
            if (!Recover()) return;
            for (var i = 0; i < _items.Count; i++)
            {
                var item = update(_items[i]);
                if (ReferenceEquals(item, _items[i])) continue;
                _items[i] = item;
                _needsRewrite = true;
            }
            if (_needsRewrite) _needsRewrite = !Rewrite();
        }
    }

    /// <summary>Screenshots and tests: replace what is in memory (nothing written).</summary>
    internal void Replace(IEnumerable<T> items)
    {
        lock (_lock)
        {
            _loaded = true;
            _waiting.Clear();
            _needsRewrite = false;
            _items.Clear();
            _items.AddRange(items);
        }
    }

    private bool Recover(bool persist = true)
    {
        if (!_loaded && !TryLoad()) return false;
        foreach (var item in _waiting)
        {
            var i = _items.FindIndex(x => _id(x) == _id(item));
            if (i >= 0) _items[i] = item;
            else _items.Add(item);
        }
        if (_waiting.Count > 0)
        {
            if (_items.Count > Keep) _items.RemoveRange(0, _items.Count - Keep);
            _waiting.Clear();
            _needsRewrite = true;
        }
        if (persist && _needsRewrite) _needsRewrite = !Rewrite();
        return true;
    }

    private bool TryLoad()
    {
        var items = new List<T>();
        try
        {
            if (_path is null) return _loaded = true;
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0) continue;
                try
                {
                    if (JsonSerializer.Deserialize<T>(line, AlertJournal.LineJson) is { } item)
                    {
                        items.RemoveAll(x => _id(x) == _id(item));
                        items.Add(item);
                        if (items.Count > Keep) items.RemoveAt(0);
                    }
                }
                catch (JsonException) { /* skip a damaged line */ }
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        _items.AddRange(items);
        return _loaded = true;
    }

    private bool Append(T item)
    {
        if (_path is null) return true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            JsonLineAppend.Write(_path, JsonSerializer.Serialize(item, AlertJournal.LineJson));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private bool Rewrite()
    {
        if (_path is null) return true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, string.Concat(_items.Select(x => JsonSerializer.Serialize(x, AlertJournal.LineJson) + "\n")));
            File.Move(temp, _path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}

internal static class JsonLineAppend
{
    public static void Write(string path, string line)
    {
        using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        if (stream.Length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n') stream.WriteByte((byte)'\n');
        }
        stream.Write(Encoding.UTF8.GetBytes(line + "\n"));
    }
}
