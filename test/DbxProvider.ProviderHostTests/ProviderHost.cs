using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management.Automation;
using System.Text;
using IntelliTect.Dropbox;

namespace DbxProvider.ProviderHostTests;

/// <summary>
/// Runs a script in an in-process PowerShell that has the module loaded and a
/// <c>Dbx:</c> drive backed by a <see cref="FakeDropboxServiceClient"/>.
/// </summary>
internal static class ProviderHost
{
    internal sealed record Result(
        IReadOnlyList<PSObject> Output,
        IReadOnlyList<ErrorRecord> Errors,
        IReadOnlyList<string> Warnings)
    {
        public string ErrorText => string.Join("\n", Errors.Select(e => e.ToString()));
    }

    public static DropboxItem Folder(string path) =>
        new() { Name = path[(path.LastIndexOf('/') + 1)..], Path = path, IsFolder = true, Id = "id:" + path };

    public static DropboxItem File(string path, ulong length = 1) =>
        new() { Name = path[(path.LastIndexOf('/') + 1)..], Path = path, IsFolder = false, Id = "id:" + path, Length = length };

    /// <summary>A drive holding a folder <c>A</c> with the file <c>b.txt</c>, whose content is <c>old</c>.</summary>
    public static FakeDropboxServiceClient FolderWithAFile()
    {
        var fake = new FakeDropboxServiceClient(new[] { Folder("/A") });
        fake.SeedFile("/A/b.txt", Encoding.UTF8.GetBytes("old"));
        return fake;
    }

    /// <summary>Runs <paramref name="command"/>. A terminating error is added to the errors.</summary>
    public static Result Run(DropboxServiceClient fake, string command)
    {
        using var ps = PowerShell.Create();
        ps.Runspace.SessionStateProxy.SetVariable("fake", fake);
        ps.Runspace.SessionStateProxy.SetVariable("dllPath", Path.Combine(AppContext.BaseDirectory, "DbxProvider.dll"));
        ps.AddScript("""
            Import-Module $dllPath
            $drive = [System.Management.Automation.PSDriveInfo]::new('Dbx', (Get-PSProvider Dropbox), '\', 'fake', $null)
            $ExecutionContext.SessionState.Drive.New([DbxProvider.Provider.DropboxDriveInfo]::new($drive, $fake), 'global') | Out-Null
            """).Invoke();
        if (ps.HadErrors) throw new InvalidOperationException("The test drive did not start: " + ps.Streams.Error[0]);

        ps.Commands.Clear();
        var output = new List<PSObject>();
        var errors = new List<ErrorRecord>();
        try { ps.AddScript(command).Invoke(null, output); }
        catch (RuntimeException ex) { errors.Add(ex.ErrorRecord); }
        errors.AddRange(ps.Streams.Error);
        return new Result(output, errors, ps.Streams.Warning.Select(w => w.Message).ToList());
    }
}
