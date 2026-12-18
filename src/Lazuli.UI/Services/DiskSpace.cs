namespace Lazuli.UI.Services;

internal static class DiskSpace
{
    public static void EnsureAvailable(string path, long required)
    {
        long? available = null;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (root is not null)
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady) available = drive.AvailableFreeSpace;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        if (available < required) throw new IOException($"Not enough free disk space. At least {required / 1048576 + 1} MB is needed for this operation.");
    }
}
