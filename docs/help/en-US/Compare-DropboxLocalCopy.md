---
external help file: DbxProvider.dll-Help.xml
Module Name: DbxProvider
online version:
schema: 2.0.0
---

# Compare-DropboxLocalCopy

## SYNOPSIS

Checks every file in a local folder outside Dropbox against your Dropbox account, including version history, and writes a manifest.

## SYNTAX

```
Compare-DropboxLocalCopy [-Path] <String> [[-DropboxRoot] <String>] -ManifestPath <String> [-IncludeElsewhere]
 [-AddDifferingAsVersion] [-DriveName <String>] [-ProgressAction <ActionPreference>] [-WhatIf] [-Confirm]
 [<CommonParameters>]
```

## DESCRIPTION

Use this cmdlet to find out which files in a local folder Dropbox already has, so that you can remove the local copies safely. A typical folder is an old copy of the Dropbox folder that is no longer synced.

For each local file, the cmdlet computes the Dropbox content hash locally (SHA-256 of each 4 MiB block, then SHA-256 of the joined block hashes). It never downloads file content. It compares the hash with Dropbox in this order:

1. The current file at the matching path. `-DropboxRoot` maps the local folder to a Dropbox folder.
2. With `-IncludeElsewhere`: a current file anywhere in the account with the same hash. The candidates come from the metadata cache, and each one is confirmed with a live Dropbox call.
3. Every version of the file at the matching path (the newest 100, the API maximum).

Each file gets one status in the manifest:

| Status | Meaning |
|---|---|
| MatchedCurrent | The current Dropbox file at the matching path has the same content. |
| MatchedElsewhere | A current Dropbox file at another path has the same content (`MatchedPath`). |
| MatchedRevision | An older version at the matching path has the same content (`MatchedRev`). |
| MatchedDeletedRevision | The Dropbox file at the matching path is deleted; a version in its history has the same content. |
| Differs | A Dropbox file exists at the matching path with different content, and no match was found. |
| NotInDropbox | Nothing at the matching path and no match was found. Without `-IncludeElsewhere`, other paths were not checked (`ElsewhereChecked` is False). |
| Skipped | Not hashed: a junction or symlink, a cloud placeholder, an empty file, or a folder that could not be listed (`Note` says which). |
| Error | The check failed. Nothing is known about the file; keep it. |

The cmdlet writes one manifest row per file and returns one summary row per status, with the number of files and bytes. `Remove-DropboxLocalCopy` reads the manifest.

**Safety rules.** The cmdlet is report-only unless you use `-AddDifferingAsVersion`.

- It never follows a junction, symlink or other reparse point. It refuses a folder that is one, or that is reached through one (a junction or symlink in a folder above it).
- It skips cloud placeholders (online-only files) without opening them, so they are not downloaded. It also skips empty files.
- It refuses a folder that is inside the Dropbox sync folder, or that contains it. It reads the sync folder from the Dropbox client's `info.json` (under `%LOCALAPPDATA%\Dropbox` or `%APPDATA%\Dropbox`) and compares final paths, so a junction cannot hide it. A match is therefore always a different file, never the Dropbox copy seen twice.
- It checks that each opened file resolves inside the scanned folder, and it records hard-linked files.
- When every checked file matches and nothing would be kept, it writes a RED FLAG warning. That is how a folder looks when it is compared with itself. Files that were skipped or had errors do not count.

**Versions expire.** Dropbox keeps older versions only for the version-history period of your plan (for example 30 days on Basic and Plus, longer on other plans). A MatchedRevision or MatchedDeletedRevision file is safe to remove only while that version exists. Versions are listed by path, so versions from before the file was moved or renamed are not seen.

**-AddDifferingAsVersion.** For each Differs file, the cmdlet stores the local content as an older version of the Dropbox file and keeps the current content on top:

1. It uploads the local file to the same path in update mode, tied to the current revision. If the Dropbox file changed after the check, Dropbox refuses the upload and nothing is written. The upload is muted and keeps the local file's modified time.
2. It restores the previous current revision, so the current content is on top again.
3. It checks by content hash that the current content is the original and that the local content is in the history.

The file then shows as MatchedRevision with the new `MatchedRev`. This adds two versions to the file, and linked computers sync both changes. If the upload call fails, the cmdlet reads the Dropbox file again before it reports anything: when the upload landed anyway (for example, the response was lost), it still restores the previous revision. Once an upload starts, the cmdlet finishes the restore even if you press Ctrl+C. If the restore fails, the cmdlet stops with an error that gives the exact `Restore-DropboxRevision` command to run. The added version expires like any other version.

## EXAMPLES

### Example 1: Report what Dropbox already has
```powershell
PS> Compare-DropboxLocalCopy -Path C:\Dropbox.old -DropboxRoot / -ManifestPath $env:LOCALAPPDATA\DbxProvider\old.csv -IncludeElsewhere

Status                 Files         Bytes     GB
------                 -----         -----     --
MatchedCurrent          1210    5368709120   5.00
MatchedElsewhere        3104   53687091200  50.00
Differs                  301   18253611008  17.00
NotInDropbox             120    1073741824   1.00
Skipped                 9448     676457349   0.63
```

Checks every file in `C:\Dropbox.old` against the matching path under the account root, its versions, and every other file in the account. Build the metadata cache first with `Build-DropboxCacheAll.ps1`.

### Example 2: Look only at the matching paths
```powershell
PS> Compare-DropboxLocalCopy C:\Backup\Photos /Photos -ManifestPath C:\Temp\photos.csv
```

Compares `C:\Backup\Photos` with `/Photos`, without the metadata cache.

### Example 3: Preview, then store differing files as older versions
```powershell
PS> Compare-DropboxLocalCopy C:\Dropbox.old\Photos /Photos -ManifestPath C:\Temp\photos.csv -AddDifferingAsVersion -WhatIf
PS> Compare-DropboxLocalCopy C:\Dropbox.old\Photos /Photos -ManifestPath C:\Temp\photos.csv -AddDifferingAsVersion
```

The first command lists the files that would be added as versions. The second asks for confirmation before each upload; add `-Confirm:$false` to skip the prompts.

## PARAMETERS

### -AddDifferingAsVersion

For each file whose status is Differs, upload the local content as an older version of the Dropbox file at the matching path, then restore the previous current revision so the current content stays on top. Supports `-WhatIf` and `-Confirm`. Versions expire after your plan's version-history period.

```yaml
Type: SwitchParameter
Parameter Sets: (All)
Aliases:

Required: False
Position: Named
Default value: False
Accept pipeline input: False
Accept wildcard characters: False
```

### -DriveName

Name of the Dropbox PSDrive previously created by `Connect-Dropbox`.
Defaults to `Dbx`. Specify a different name when you have connected
to multiple Dropbox accounts in the same session.

```yaml
Type: String
Parameter Sets: (All)
Aliases:

Required: False
Position: Named
Default value: Dbx
Accept pipeline input: False
Accept wildcard characters: False
```

### -DropboxRoot

The Dropbox folder that matches `-Path`. A local file at `<Path>\a\b.jpg` is compared with `<DropboxRoot>/a/b.jpg`. Defaults to the account root (`/`).

```yaml
Type: String
Parameter Sets: (All)
Aliases:

Required: False
Position: 1
Default value: /
Accept pipeline input: False
Accept wildcard characters: False
```

### -IncludeElsewhere

Also look for each file's content anywhere in the account. The candidates come from the metadata cache, which is refreshed first; each hit is confirmed with a live Dropbox call. The cmdlet stops with an error when the cache is empty. Build it with `Build-DropboxCacheAll.ps1`.

```yaml
Type: SwitchParameter
Parameter Sets: (All)
Aliases:

Required: False
Position: Named
Default value: False
Accept pipeline input: False
Accept wildcard characters: False
```

### -ManifestPath

Where to write the CSV manifest, one row per file. The file is replaced if it exists. It must be outside `-Path` and outside the Dropbox sync folder.

```yaml
Type: String
Parameter Sets: (All)
Aliases:

Required: True
Position: Named
Default value: None
Accept pipeline input: False
Accept wildcard characters: False
```

### -Path

The local folder to check. Neither the folder nor any folder above it may be a junction or symlink, and it must be outside the Dropbox sync folder. Check one folder per run: each run writes one manifest, so the parameter does not take pipeline input.

```yaml
Type: String
Parameter Sets: (All)
Aliases: LiteralPath

Required: True
Position: 0
Default value: None
Accept pipeline input: False
Accept wildcard characters: False
```

### -ProgressAction

Standard PowerShell common parameter that controls how progress records
are reported. See [about_CommonParameters](https://learn.microsoft.com/powershell/module/microsoft.powershell.core/about/about_commonparameters).

```yaml
Type: ActionPreference
Parameter Sets: (All)
Aliases: proga

Required: False
Position: Named
Default value: None
Accept pipeline input: False
Accept wildcard characters: False
```

### -Confirm
Prompts you for confirmation before each version upload made by `-AddDifferingAsVersion`.

```yaml
Type: SwitchParameter
Parameter Sets: (All)
Aliases: cf

Required: False
Position: Named
Default value: None
Accept pipeline input: False
Accept wildcard characters: False
```

### -WhatIf
Shows which files `-AddDifferingAsVersion` would upload, without uploading them. The comparison and the manifest still run.

```yaml
Type: SwitchParameter
Parameter Sets: (All)
Aliases: wi

Required: False
Position: Named
Default value: None
Accept pipeline input: False
Accept wildcard characters: False
```

### CommonParameters
This cmdlet supports the common parameters: -Debug, -ErrorAction, -ErrorVariable, -InformationAction, -InformationVariable, -OutVariable, -OutBuffer, -PipelineVariable, -Verbose, -WarningAction, and -WarningVariable. For more information, see [about_CommonParameters](http://go.microsoft.com/fwlink/?LinkID=113216).

## INPUTS

### None

You cannot pipe input to this cmdlet.

## OUTPUTS

### DbxProvider.Services.LocalCopy.LocalCopySummary

## NOTES

The manifest columns are LocalRoot, LocalPath, RelativePath, Length, LastWriteTimeUtc, ContentHash, LinkCount, Status, DropboxPath, CurrentRev, CurrentContentHash, MatchedRev, MatchedPath, ElsewhereCount, ElsewhereChecked, RevisionsChecked, RevisionsTruncated and Note.

## RELATED LINKS

[Remove-DropboxLocalCopy](Remove-DropboxLocalCopy.md)

[Get-DropboxRevision](Get-DropboxRevision.md)

[Restore-DropboxRevision](Restore-DropboxRevision.md)

[Build-DropboxCache](Build-DropboxCache.md)
