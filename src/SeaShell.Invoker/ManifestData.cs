using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SeaShell.Invoker;

/// <summary>
/// Deserialization target for .sea.json manifest files.
/// Previously duplicated in both ScriptRunner (CLI) and ScriptHost (Host).
/// </summary>
public sealed class ManifestData
{
	public string? ScriptPath { get; set; }
	public string[]? Sources { get; set; }
	public Dictionary<string, string>? Packages { get; set; }
	public string[]? Assemblies { get; set; }

	/// <summary>Read a manifest. JsonSerializer's reflection cost every script start some 20 ms.</summary>
	public static ManifestData Read(string path)
	{
		using var json = JsonDocument.Parse(File.ReadAllBytes(path));
		var root = json.RootElement;
		return new ManifestData
		{
			ScriptPath = root.TryGetProperty("scriptPath", out var script) ? script.GetString() : null,
			Sources = Strings(root, "sources"),
			Packages = root.TryGetProperty("packages", out var packages) && packages.ValueKind == JsonValueKind.Object
				? packages.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!)
				: null,
			Assemblies = Strings(root, "assemblies"),
		};
	}

	private static string[]? Strings(JsonElement root, string name) =>
		root.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array
			? values.EnumerateArray().Select(v => v.GetString()!).ToArray()
			: null;
}
