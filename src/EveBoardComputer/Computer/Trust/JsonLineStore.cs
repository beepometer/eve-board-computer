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
    private bool _loaded;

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
            EnsureLoaded();
            return _items.ToList();
        }
    }

    public T? Find(string id)
    {
        lock (_lock)
        {
            EnsureLoaded();
            return _items.LastOrDefault(x => _id(x) == id);
        }
    }

    /// <summary>Add, or replace the entry with the same ID (then the file is rewritten).</summary>
    public void Put(T item)
    {
        lock (_lock)
        {
            EnsureLoaded();
            var i = _items.FindIndex(x => _id(x) == _id(item));
            if (i >= 0)
            {
                _items[i] = item;
                Rewrite();
                return;
            }
            _items.Add(item);
            if (_items.Count > Keep)
            {
                _items.RemoveRange(0, _items.Count - Keep);
                Rewrite();
            }
            else
                Append(item);
        }
    }

    /// <summary>Screenshots and tests: replace what is in memory (nothing written).</summary>
    internal void Replace(IEnumerable<T> items)
    {
        lock (_lock)
        {
            _loaded = true;
            _items.Clear();
            _items.AddRange(items);
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        if (_path is null || !File.Exists(_path)) return;
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0) continue;
                try
                {
                    if (JsonSerializer.Deserialize<T>(line, AlertJournal.LineJson) is { } item)
                    {
                        _items.RemoveAll(x => _id(x) == _id(item));
                        _items.Add(item);
                    }
                }
                catch (JsonException) { /* skip a damaged line */ }
            }
            if (_items.Count > Keep) _items.RemoveRange(0, _items.Count - Keep);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* starts empty */ }
    }

    private void Append(T item)
    {
        if (_path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.AppendAllText(_path, JsonSerializer.Serialize(item, AlertJournal.LineJson) + "\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Rewrite()
    {
        if (_path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, string.Concat(_items.Select(x => JsonSerializer.Serialize(x, AlertJournal.LineJson) + "\n")));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
