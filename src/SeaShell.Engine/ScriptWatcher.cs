using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SeaShell.Engine;

/// <summary>
/// Watches a set of source files for changes with debouncing.
/// Fires Changed event after a debounce period (editor saves can cause multiple events).
/// </summary>
public sealed class ScriptWatcher : IDisposable
{
	private readonly Dictionary<string, FileSystemWatcher> _watchers = new(CacheTracker.PathComparer);
	private readonly Timer _debounce;
	private readonly int _debounceMs;

	/// <summary>Fires after debounce period when any watched file changes.</summary>
	public event Action<string>? Changed;

	public ScriptWatcher(IEnumerable<string> filePaths, int debounceMs = 300)
	{
		_debounceMs = debounceMs;
		_debounce = new Timer(OnDebounceElapsed);
		Update(filePaths);
	}

	/// <summary>Watch these files from now on. A change that was already seen is still reported.</summary>
	public void Update(IEnumerable<string> filePaths)
	{
		var wanted = new HashSet<string>(filePaths, CacheTracker.PathComparer);
		foreach (var path in _watchers.Keys.Where(p => !wanted.Contains(p)).ToList())
		{
			_watchers[path].Dispose();
			_watchers.Remove(path);
		}

		foreach (var filePath in wanted)
		{
			if (_watchers.ContainsKey(filePath)) continue;
			var dir = Path.GetDirectoryName(filePath);
			var file = Path.GetFileName(filePath);
			if (dir == null || file == null) continue;
			if (!Directory.Exists(dir)) continue;

			var watcher = new FileSystemWatcher(dir, file)
			{
				NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
				EnableRaisingEvents = true,
			};
			// Watch all mutation types — editors may delete+create (sed -i, vim),
			// rename-over (VS Code, Notepad++), or modify in-place.
			watcher.Changed += OnFileChanged;
			watcher.Created += OnFileChanged;
			watcher.Renamed += (s, e) => OnFileChanged(s, e);
			_watchers.Add(filePath, watcher);
		}
	}

	private string? _lastChangedFile;

	private void OnFileChanged(object sender, FileSystemEventArgs e)
	{
		_lastChangedFile = e.FullPath;
		_debounce.Change(_debounceMs, Timeout.Infinite);
	}

	private void OnDebounceElapsed(object? state)
	{
		var file = _lastChangedFile;
		if (file != null)
			Changed?.Invoke(file);
	}

	public void Dispose()
	{
		_debounce.Dispose();
		foreach (var w in _watchers.Values)
		{
			w.EnableRaisingEvents = false;
			w.Dispose();
		}
	}
}
