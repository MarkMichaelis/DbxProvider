using System;
using System.Management.Automation;
using IntelliTect.Dropbox;

namespace DbxProvider.Cmdlets
{
    /// <summary>Creates a shared link for a Dropbox file or folder.</summary>
    [Cmdlet(VerbsCommon.New, "DropboxSharedLink")]
    [OutputType(typeof(DropboxSharedLink))]
    public class NewDropboxSharedLinkCommand : DropboxCmdletBase
    {
        [Parameter(Mandatory = true, Position = 0, ValueFromPipeline = true,
            ValueFromPipelineByPropertyName = true)]
        [Alias("FullName")]
        public string Path { get; set; } = string.Empty;

        [Parameter]
        [ValidateSet("public", "team_only", "password")]
        public string? Visibility { get; set; }

        [Parameter]
        public DateTime? Expires { get; set; }

        protected override void ProcessRecord()
        {
            try
            {
                var service = GetService();
                var link = Run(ct => service.CreateSharedLinkAsync(Path, Visibility, Expires, cancellationToken: ct));
                WriteObject(link);
            }
            catch (Exception ex) when (ex is not PipelineStoppedException)
            {
                WriteError(new ErrorRecord(ex, "CreateSharedLinkFailed",
                    ErrorCategory.WriteError, Path));
            }
        }
    }

    /// <summary>Lists shared links for a Dropbox path or all shared links.</summary>
    [Cmdlet(VerbsCommon.Get, "DropboxSharedLink")]
    [OutputType(typeof(DropboxSharedLink))]
    public class GetDropboxSharedLinkCommand : DropboxCmdletBase
    {
        [Parameter(Position = 0, ValueFromPipeline = true,
            ValueFromPipelineByPropertyName = true)]
        [Alias("FullName")]
        public string? Path { get; set; }

        [Parameter(ParameterSetName = "ByUrl")]
        public string? Url { get; set; }

        protected override void ProcessRecord()
        {
            try
            {
                var service = GetService();

                if (!string.IsNullOrEmpty(Url))
                {
                    var link = Run(ct => service.GetSharedLinkMetadataAsync(Url, cancellationToken: ct));
                    WriteObject(link);
                }
                else
                {
                    var links = Run(ct => service.ListSharedLinksAsync(Path, cancellationToken: ct));
                    foreach (var link in links)
                    {
                        WriteObject(link);
                    }
                }
            }
            catch (Exception ex) when (ex is not PipelineStoppedException)
            {
                WriteError(new ErrorRecord(ex, "GetSharedLinkFailed",
                    ErrorCategory.ReadError, Path));
            }
        }
    }

    /// <summary>Revokes a shared link.</summary>
    [Cmdlet(VerbsCommon.Remove, "DropboxSharedLink", SupportsShouldProcess = true)]
    public class RemoveDropboxSharedLinkCommand : DropboxCmdletBase
    {
        [Parameter(Mandatory = true, Position = 0, ValueFromPipeline = true,
            ValueFromPipelineByPropertyName = true)]
        public string Url { get; set; } = string.Empty;

        protected override void ProcessRecord()
        {
            try
            {
                if (ShouldProcess(Url, "Revoke shared link"))
                {
                    var service = GetService();
                    Run(ct => service.RevokeSharedLinkAsync(Url, cancellationToken: ct));
                    WriteVerbose($"Revoked shared link: {Url}");
                }
            }
            catch (Exception ex) when (ex is not PipelineStoppedException)
            {
                WriteError(new ErrorRecord(ex, "RevokeSharedLinkFailed",
                    ErrorCategory.WriteError, Url));
            }
        }
    }
}