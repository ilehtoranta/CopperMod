using CopperMod.Abstractions;
using CopperMod.Rendering;
using CopperMod.Replayers;

namespace CopperMod;

internal static class ModuleFileNavigator
{
	private static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;

	public static string? ResolveNextFilePath(string? currentPath)
	{
		return ResolveAdjacentFilePath(currentPath, 1);
	}

	public static string? ResolvePreviousFilePath(string? currentPath)
	{
		return ResolveAdjacentFilePath(currentPath, -1);
	}

	private static string? ResolveAdjacentFilePath(string? currentPath, int delta)
	{
		if (string.IsNullOrWhiteSpace(currentPath))
		{
			return null;
		}

		var fullPath = Path.GetFullPath(currentPath);
		if (!File.Exists(fullPath))
		{
			return null;
		}

		var directoryPath = Path.GetDirectoryName(fullPath);
		if (string.IsNullOrWhiteSpace(directoryPath))
		{
			return null;
		}

		// Check the current directory and adjacent album folders. Probing
		// candidates for playable content must not turn into a whole-drive scan.
		var directory = new DirectoryInfo(directoryPath);
		var entries = EnumerateSortedEntries(directory.FullName);
		var index = FindEntryIndex(entries, fullPath);
		if (index < 0) return null;

		var adjacent = FindModule(entries, index, delta);
		if (adjacent != null || directory.Parent?.Parent == null) return adjacent;

		var siblings = EnumerateSortedEntries(directory.Parent.FullName);
		var folderIndex = FindEntryIndex(siblings, directory.FullName);
		return folderIndex < 0 ? null : FindModule(siblings, folderIndex, delta);
	}

	private static string? FindModule(IReadOnlyList<FileSystemEntry> entries, int index, int delta)
	{
		for (var i = index + delta; i >= 0 && i < entries.Count; i += delta)
		{
			var entry = entries[i];
			if (!entry.IsDirectory)
			{
				if (IsModule(entry.Path)) return entry.Path;
				continue;
			}

			var children = EnumerateSortedEntries(entry.Path);
			var match = FindModule(children, delta > 0 ? -1 : children.Count, delta);
			if (match != null) return match;
		}

		return null;
	}

	private static bool IsModule(string path)
	{
		// Avoid opening unrelated downloads. Amiga collections also use
		// extensionless names and prefixes such as mod.name and mdat.name.
		var name = Path.GetFileName(path);
		var extension = Path.GetExtension(name).ToLowerInvariant();
		if (extension is not ("" or ".mod" or ".med" or ".mmd0" or ".mmd1" or ".mmd2" or ".mmd3"
			or ".ahx" or ".thx" or ".cust" or ".tfx" or ".tfmx" or ".sid" or ".prg" or ".crt"
			or ".zip" or ".lha" or ".lzh") &&
			name.Split('.', 2)[0].ToLowerInvariant() is not ("mod" or "med" or "ahx" or "thx" or "cust" or "mdat" or "tfmx"))
			return false;

		try
		{
			// Keep discovery bounded even for unrelated large, extensionless files.
			if (new FileInfo(path).Length > 256L * 1024 * 1024) return false;
			var data = File.ReadAllBytes(path);
			if (ModuleArchive.IsArchive(data))
				return ModuleFormatRegistry.GetArchiveMembers(ModuleArchive.Open(data), ModuleAudioPlayer.SupportedFormats).Count != 0;

			var context = new ModuleLoadContext(data, path);
			return ModuleAudioPlayer.SupportedFormats.Any(format => format is IModuleFormatWithContext contextual
				? contextual.CanLoad(context)
				: format.CanLoad(data));
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ModuleLoadException)
		{
			return false;
		}
	}

	private static List<FileSystemEntry> EnumerateSortedEntries(string directoryPath)
	{
		try
		{
			return Directory.EnumerateFileSystemEntries(directoryPath, "*", new EnumerationOptions
				{
					AttributesToSkip = FileAttributes.ReparsePoint,
					IgnoreInaccessible = true
				})
				.Select(path => new FileSystemEntry(Path.GetFullPath(path), Directory.Exists(path)))
				.OrderBy(entry => Path.GetFileName(entry.Path), NameComparer)
				.ThenBy(entry => Path.GetFileName(entry.Path), StringComparer.Ordinal)
				.ToList();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
		{
			return new List<FileSystemEntry>();
		}
	}

	private static int FindEntryIndex(IReadOnlyList<FileSystemEntry> entries, string path)
	{
		for (var i = 0; i < entries.Count; i++)
		{
			if (string.Equals(entries[i].Path, path, StringComparison.OrdinalIgnoreCase))
			{
				return i;
			}
		}

		return -1;
	}

	private readonly struct FileSystemEntry
	{
		public FileSystemEntry(string path, bool isDirectory)
		{
			Path = path;
			IsDirectory = isDirectory;
		}

		public string Path { get; }

		public bool IsDirectory { get; }
	}
}
