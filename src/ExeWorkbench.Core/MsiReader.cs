using System.Runtime.InteropServices;
using System.Text;

namespace ExeWorkbench.Core;

internal sealed class MsiReader : IDisposable
{
    private readonly uint _database;

    private MsiReader(uint database) => _database = database;

    public static MsiReader? Open(string path) =>
        MsiOpenDatabaseW(path, IntPtr.Zero, out var database) == 0 ? new MsiReader(database) : null;

    public IReadOnlyDictionary<string, string> PayloadNames()
    {
        var components = Query("SELECT `Component`, `Directory_` FROM `Component`", 2)
            .GroupBy(row => row[0], StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First()[1], StringComparer.OrdinalIgnoreCase);
        var directories = Query("SELECT `Directory`, `Directory_Parent`, `DefaultDir` FROM `Directory`", 3)
            .GroupBy(row => row[0], StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Query("SELECT `File`, `Component_`, `FileName` FROM `File`", 3))
        {
            var parts = new Stack<string>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var directory = components.GetValueOrDefault(row[1]);
            while (directory is not null && visited.Count < 40 && visited.Add(directory) && directories.TryGetValue(directory, out var entry))
            {
                var folder = LongName(entry[2].Split(':')[0]);
                if (folder is not ("." or "" or "SourceDir")) parts.Push(folder);
                directory = entry[1];
            }
            names.TryAdd(row[0], string.Join('\\', parts.Append(LongName(row[2]))));
        }
        return names;
    }

    public async Task CollectDetailsAsync(AnalysisWorkspace workspace, string outputRoot, CancellationToken cancellationToken)
    {
        var fields = Query("SELECT `Property`, `Value` FROM `Property`", 2)
            .Where(row => row[0] is "ProductName" or "ProductVersion" or "Manufacturer" or "ProductCode" or "ARPCOMMENTS")
            .Select(row => $"{row[0]}: {row[1]}").ToArray();
        if (fields.Length > 0) workspace.Reports.Add(new AnalysisReport("MSI · product properties", string.Join('\n', fields)));

        var index = 0;
        foreach (var row in Query("SELECT `Dialog_`, `Type`, `Text` FROM `Control`", 3).Where(row =>
                     row[0].Contains("License", StringComparison.OrdinalIgnoreCase) && row[1] == "ScrollableText" && row[2].Length > 40).Take(10))
        {
            var extension = row[2].StartsWith("{\\rtf", StringComparison.OrdinalIgnoreCase) ? ".rtf" : ".txt";
            var path = WorkspacePaths.Resolve(Path.Combine(outputRoot, "Installer notices"), $"License dialog {++index}{extension}");
            await using var output = WorkspacePaths.CreateFile(path);
            await output.WriteAsync(Encoding.UTF8.GetBytes(row[2]), cancellationToken);
        }
    }

    private static string LongName(string value) => value.Split('|')[^1];

    private IEnumerable<string[]> Query(string query, int columns)
    {
        if (MsiDatabaseOpenViewW(_database, query, out var view) != 0) yield break;
        try
        {
            if (MsiViewExecute(view, 0) != 0) yield break;
            for (var count = 0; count < 10000 && MsiViewFetch(view, out var record) == 0; count++)
            {
                try
                {
                    var row = new string[columns];
                    for (uint field = 1; field <= columns; field++) row[field - 1] = ReadString(record, field);
                    yield return row;
                }
                finally { MsiCloseHandle(record); }
            }
        }
        finally { MsiCloseHandle(view); }
    }

    private static string ReadString(uint record, uint field)
    {
        uint length = 0;
        MsiRecordGetStringW(record, field, null, ref length);
        if (length == 0 || length > 256 * 1024) return "";
        var text = new StringBuilder(checked((int)++length));
        return MsiRecordGetStringW(record, field, text, ref length) == 0 ? text.ToString() : "";
    }

    public void Dispose() => MsiCloseHandle(_database);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiOpenDatabaseW(string path, IntPtr persistence, out uint database);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiDatabaseOpenViewW(uint database, string query, out uint view);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiViewExecute(uint view, uint record);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiViewFetch(uint view, out uint record);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiRecordGetStringW(uint record, uint field, [Out] StringBuilder? value, ref uint length);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiCloseHandle(uint handle);
}
