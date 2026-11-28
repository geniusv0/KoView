namespace KoVideo;

internal sealed partial class PlayerWindow
{
    private const long FolderRefreshInterval = 30_000;
    private static readonly StringComparer PlaylistPathComparer = StringComparer.OrdinalIgnoreCase;
    private FolderPlaylist? folderPlaylist;

    private sealed class FolderPlaylist(string directory, bool includePhotos, string[] knownFiles)
    {
        public string Directory { get; } = directory;
        public bool IncludePhotos { get; } = includePhotos;
        public string[] KnownFiles { get; set; } = knownFiles;
        public long NextScan { get; set; } = Environment.TickCount64 + FolderRefreshInterval;
        public Task<string[]?>? PendingScan { get; set; }
    }

    private static string[]? ScanPlaylistFolder(string directory, bool includePhotos)
    {
        try
        {
            return Directory.EnumerateFiles(directory)
                .Where(candidate => VideoExtensions.Contains(Path.GetExtension(candidate)) ||
                    (includePhotos && IsPhoto(candidate)))
                .OrderBy(Path.GetFileName, Comparer<string?>.Create(StrCmpLogicalW))
                .ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void UpdateFolderPlaylist()
    {
        if (folderPlaylist is not { } watch)
            return;

        if (watch.PendingScan is { } scan)
        {
            if (!scan.IsCompleted || playlistList?.ContextMenuStrip?.Visible == true ||
                (playlistList is not null && Control.MouseButtons.HasFlag(MouseButtons.Left)))
                return;

            watch.PendingScan = null;
            if (scan.GetAwaiter().GetResult() is { } files)
            {
                var updated = MergeFolderPlaylist(folderVideos, watch.KnownFiles, files);
                watch.KnownFiles = files;
                if (updated is not null)
                {
                    string? selected = VisiblePlaylistFile(playlistList?.SelectedIndex ?? -1);
                    string? top = VisiblePlaylistFile(playlistList?.TopIndex ?? -1);
                    folderVideos = updated;
                    folderIndex = Array.FindIndex(updated, file => PlaylistPathComparer.Equals(file, path));
                    var available = new HashSet<string>(updated, PlaylistPathComparer);
                    failedFiles.RemoveWhere(file => !available.Contains(file));
                    RefreshPlaylist();
                    RestorePlaylistView(selected, top);
                }
            }
        }

        long now = Environment.TickCount64;
        if (now >= watch.NextScan)
        {
            watch.NextScan = now + FolderRefreshInterval;
            watch.PendingScan = Task.Run(() => ScanPlaylistFolder(watch.Directory, watch.IncludePhotos));
        }
    }

    private static string[]? MergeFolderPlaylist(string[] playlist, string[] previous, string[] scanned)
    {
        var currentFiles = new HashSet<string>(scanned, PlaylistPathComparer);
        var previousFiles = new HashSet<string>(previous, PlaylistPathComparer);
        if (currentFiles.SetEquals(previousFiles))
            return null;

        // Keep the order of existing rows, including entries explicitly added from another folder.
        var retained = playlist.Where(file => !previousFiles.Contains(file) || currentFiles.Contains(file)).ToList();
        var listed = new HashSet<string>(retained, PlaylistPathComparer);
        retained.AddRange(scanned.Where(file => !previousFiles.Contains(file) && listed.Add(file)));
        return retained.SequenceEqual(playlist, PlaylistPathComparer) ? null : retained.ToArray();
    }

    private string? VisiblePlaylistFile(int row)
    {
        int index = PlaylistIndex(row);
        return index >= 0 ? folderVideos[index] : null;
    }

    private void RestorePlaylistView(string? selected, string? top)
    {
        if (playlistList is not { } list)
            return;
        if (selected is not null)
        {
            int row = visiblePlaylist.FindIndex(index => PlaylistPathComparer.Equals(folderVideos[index], selected));
            if (row >= 0)
                list.SelectedIndex = row;
        }
        if (top is not null)
        {
            int row = visiblePlaylist.FindIndex(index => PlaylistPathComparer.Equals(folderVideos[index], top));
            if (row >= 0)
                list.TopIndex = row;
        }
    }
}
