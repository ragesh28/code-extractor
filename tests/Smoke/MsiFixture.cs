using System.Diagnostics;
using System.Runtime.InteropServices;

internal static class MsiFixture
{
    public static async Task<string> CreateAsync(string directory, string assembly)
    {
        var member = Path.Combine(directory, "AppFileId");
        var cabinet = Path.Combine(directory, "payload.cab");
        var path = Path.Combine(directory, "Fixture.msi");
        File.Copy(assembly, member);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "makecab.exe"))
        { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var argument in new[] { "/D", "CompressionType=MSZIP", member, cabinet }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Could not start MakeCab.");
        await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new IOException("MakeCab did not create the fixture cabinet.");

        Check(MsiOpenDatabaseW(path, new IntPtr(3), out var database));
        try
        {
            string[] statements =
            [
                "CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` CHAR(0) NOT NULL PRIMARY KEY `Property`)",
                "CREATE TABLE `Directory` (`Directory` CHAR(72) NOT NULL, `Directory_Parent` CHAR(72), `DefaultDir` CHAR(255) NOT NULL PRIMARY KEY `Directory`)",
                "CREATE TABLE `Component` (`Component` CHAR(72) NOT NULL, `Directory_` CHAR(72) NOT NULL PRIMARY KEY `Component`)",
                "CREATE TABLE `File` (`File` CHAR(72) NOT NULL, `Component_` CHAR(72) NOT NULL, `FileName` CHAR(255) NOT NULL PRIMARY KEY `File`)",
                "CREATE TABLE `Control` (`Dialog_` CHAR(72) NOT NULL, `Type` CHAR(72) NOT NULL, `Text` CHAR(0) PRIMARY KEY `Dialog_`)",
                "INSERT INTO `Property` (`Property`, `Value`) VALUES ('ProductName', 'Recovery Fixture')",
                "INSERT INTO `Directory` (`Directory`, `DefaultDir`) VALUES ('TARGETDIR', 'SourceDir')",
                "INSERT INTO `Directory` (`Directory`, `Directory_Parent`, `DefaultDir`) VALUES ('APPDIR', 'TARGETDIR', 'Fixture')",
                "INSERT INTO `Component` (`Component`, `Directory_`) VALUES ('AppComponent', 'APPDIR')",
                "INSERT INTO `File` (`File`, `Component_`, `FileName`) VALUES ('AppFileId', 'AppComponent', 'RECOVE~1.DLL|RecoveryFixture.dll')",
                "INSERT INTO `Control` (`Dialog_`, `Type`, `Text`) VALUES ('LicenseDlg', 'ScrollableText', 'SPDX-License-Identifier: MIT, licensed by the fixture contributors.')"
            ];
            foreach (var statement in statements) Execute(database, statement);
            var record = MsiCreateRecord(2);
            try
            {
                Check(MsiRecordSetStringW(record, 1, "payload.cab"));
                Check(MsiRecordSetStreamW(record, 2, cabinet));
                Execute(database, "INSERT INTO `_Streams` (`Name`, `Data`) VALUES (?, ?)", record);
            }
            finally { MsiCloseHandle(record); }
            Check(MsiDatabaseCommit(database));
        }
        finally { MsiCloseHandle(database); }
        return path;
    }

    private static void Execute(uint database, string statement, uint parameters = 0)
    {
        Check(MsiDatabaseOpenViewW(database, statement, out var view));
        try { Check(MsiViewExecute(view, parameters)); }
        finally { MsiCloseHandle(view); }
    }

    private static void Check(uint result)
    {
        if (result != 0) throw new IOException($"Could not build MSI fixture. Windows Installer error {result}.");
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiOpenDatabaseW(string path, IntPtr mode, out uint database);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiDatabaseOpenViewW(uint database, string query, out uint view);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiViewExecute(uint view, uint record);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiCreateRecord(uint fields);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiRecordSetStringW(uint record, uint field, string value);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiRecordSetStreamW(uint record, uint field, string path);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiDatabaseCommit(uint database);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiCloseHandle(uint handle);
}
