using System.IO;

namespace Reeled.Helpers;

internal static class EditorExportUi
{
    internal static string ReserveBesideSource(string source, string extension)
    {
        string directory = Path.GetDirectoryName(source)!;
        string stem = Path.GetFileNameWithoutExtension(source) + "-edited";
        for (int copy = 1; ; copy++)
        {
            var suffix = copy == 1 ? "" : $" ({copy})";
            string path = Path.Combine(directory, stem + suffix + extension);
            try
            {
                using var reservation = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                return path;
            }
            catch (IOException) when (File.Exists(path)) { }
        }
    }
}
