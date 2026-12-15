---
Module Name: DbxProvider
Module Guid: 00000000-0000-0000-0000-000000000000
Download Help Link: {{ Update Download Link }}
Help Version: 1.0.0
Locale: en-US
---

# DbxProvider Module
## Description

DbxProvider exposes the full Dropbox API as a PowerShell **provider**
(so you can `cd Dbx:\` and use `Get-ChildItem`, `Copy-Item`,
`Set-Content`, etc. against your Dropbox) plus a set of cmdlets for
operations that don't fit a file-system metaphor (sharing, tags,
revisions, batched copy/move/delete, Paper, previews, and
account info).

Start with `Connect-Dropbox` to authenticate; thereafter the rest of
the cmdlets operate against the resulting `Dbx:` drive.

## DbxProvider Cmdlets
### [Add-DropboxMember](Add-DropboxMember.md)
{{ Fill in the Description }}

### [Add-DropboxSharedFolder](Add-DropboxSharedFolder.md)
{{ Fill in the Description }}

### [Add-DropboxTag](Add-DropboxTag.md)
{{ Fill in the Description }}

### [Compare-DropboxLocalCopy](Compare-DropboxLocalCopy.md)
Checks every file in a local folder outside Dropbox against the account (current file, versions, and optionally any path) and writes a manifest; can store differing local copies as older versions.

### [Connect-Dropbox](Connect-Dropbox.md)
{{ Fill in the Description }}

### [Copy-DropboxItemBatch](Copy-DropboxItemBatch.md)
{{ Fill in the Description }}

### [Disconnect-Dropbox](Disconnect-Dropbox.md)
{{ Fill in the Description }}

### [Export-DropboxFile](Export-DropboxFile.md)
{{ Fill in the Description }}

### [Get-DropboxAccount](Get-DropboxAccount.md)
{{ Fill in the Description }}

### [Get-DropboxCredential](Get-DropboxCredential.md)
{{ Fill in the Description }}

### [Get-DropboxMember](Get-DropboxMember.md)
{{ Fill in the Description }}

### [Get-DropboxPreview](Get-DropboxPreview.md)
{{ Fill in the Description }}

### [Get-DropboxRevision](Get-DropboxRevision.md)
{{ Fill in the Description }}

### [Get-DropboxSharedFolder](Get-DropboxSharedFolder.md)
{{ Fill in the Description }}

### [Get-DropboxSharedLink](Get-DropboxSharedLink.md)
{{ Fill in the Description }}

### [Get-DropboxSpaceUsage](Get-DropboxSpaceUsage.md)
{{ Fill in the Description }}

### [Get-DropboxTag](Get-DropboxTag.md)
{{ Fill in the Description }}

### [Get-DropboxTemporaryLink](Get-DropboxTemporaryLink.md)
{{ Fill in the Description }}

### [Get-DropboxThumbnail](Get-DropboxThumbnail.md)
{{ Fill in the Description }}

### [Invoke-DropboxDownload](Invoke-DropboxDownload.md)
{{ Fill in the Description }}

### [Invoke-DropboxUpload](Invoke-DropboxUpload.md)
{{ Fill in the Description }}

### [Move-DropboxItemBatch](Move-DropboxItemBatch.md)
{{ Fill in the Description }}

### [New-DropboxPaper](New-DropboxPaper.md)
{{ Fill in the Description }}

### [New-DropboxSharedLink](New-DropboxSharedLink.md)
{{ Fill in the Description }}

### [Remove-DropboxCredential](Remove-DropboxCredential.md)
{{ Fill in the Description }}

### [Remove-DropboxItemBatch](Remove-DropboxItemBatch.md)
{{ Fill in the Description }}

### [Remove-DropboxLocalCopy](Remove-DropboxLocalCopy.md)
Deletes local files that a Compare-DropboxLocalCopy manifest shows Dropbox already has, re-checking each one first.

### [Remove-DropboxMember](Remove-DropboxMember.md)
{{ Fill in the Description }}

### [Remove-DropboxSharedFolder](Remove-DropboxSharedFolder.md)
{{ Fill in the Description }}

### [Remove-DropboxSharedLink](Remove-DropboxSharedLink.md)
{{ Fill in the Description }}

### [Remove-DropboxTag](Remove-DropboxTag.md)
{{ Fill in the Description }}

### [Restore-DropboxRevision](Restore-DropboxRevision.md)
{{ Fill in the Description }}

### [Save-DropboxUrl](Save-DropboxUrl.md)
{{ Fill in the Description }}

### [Search-Dropbox](Search-Dropbox.md)
{{ Fill in the Description }}

### [Set-DropboxCredential](Set-DropboxCredential.md)
{{ Fill in the Description }}

### [Set-DropboxPaper](Set-DropboxPaper.md)
{{ Fill in the Description }}

