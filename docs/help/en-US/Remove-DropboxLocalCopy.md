---
external help file: DbxProvider.dll-Help.xml
Module Name: DbxProvider
online version:
schema: 2.0.0
---

# Remove-DropboxLocalCopy

## SYNOPSIS

Deletes local files that a Compare-DropboxLocalCopy manifest shows Dropbox already has, after re-checking each one.

## SYNTAX

```
Remove-DropboxLocalCopy [-ManifestPath] <String> [-Status <LocalCopyStatus[]>] [-DriveName <String>]
 [-ProgressAction <ActionPreference>] [-WhatIf] [-Confirm] [<CommonParameters>]
```

## DESCRIPTION

Reads a manifest written by `Compare-DropboxLocalCopy` and deletes the local files whose status is selected by `-Status`. It deletes local files only. It never changes anything in Dropbox.

Just before each delete, the cmdlet checks the file again and keeps it if any check fails:

- The file still exists inside the manifest's local folder, and no folder on its path is a junction or symlink.
- It is not a cloud placeholder, its size is unchanged, it has one hard link, and it resolves inside the scanned folder.
- Its content hash, computed again now, equals the hash in the manifest.
- Dropbox still has the same content where the manifest says: the current file at the matching path or at `MatchedPath`, or the version `MatchedRev`.

The cmdlet also refuses to run when:

- every checked file in the manifest matched and none would be kept (a sign that a folder was compared with itself). Files that were skipped or had errors do not count. This also happens after `-AddDifferingAsVersion` turned every differing file into a match and nothing else was kept; in that case check the manifest and remove the files by hand;
- a local folder in the manifest is now a junction or symlink, or is inside (or contains) the Dropbox sync folder.

Each file produces one result with an Action of Deleted, WouldDelete (under `-WhatIf` or a declined prompt) or Kept, and a Reason. Every deletion is appended to `<ManifestPath>.deleted.log`. Files are deleted permanently, not moved to the Recycle Bin, so that the space is freed.

The cmdlet asks for confirmation before each delete by default (`ConfirmImpact` is High). It checks the local file again after the confirmation, right before the delete, so it reads each deleted file twice; large files take correspondingly longer. Run it with `-WhatIf` first.

## EXAMPLES

### Example 1: Preview, then delete current and elsewhere matches
```powershell
PS> Remove-DropboxLocalCopy -ManifestPath $env:LOCALAPPDATA\DbxProvider\old.csv -WhatIf |
      Group-Object Action | Select-Object Name, Count
PS> Remove-DropboxLocalCopy -ManifestPath $env:LOCALAPPDATA\DbxProvider\old.csv -Confirm:$false
```

The first command shows how many files would be deleted or kept. The second deletes the files that Dropbox holds as a current file (MatchedCurrent and MatchedElsewhere).

### Example 2: Also delete files that Dropbox holds only as an older version
```powershell
PS> Remove-DropboxLocalCopy C:\Temp\photos.csv -Status MatchedCurrent, MatchedElsewhere, MatchedRevision -Confirm:$false
```

Use this after `Compare-DropboxLocalCopy -AddDifferingAsVersion`. Dropbox keeps those versions only for your plan's version-history period.

## PARAMETERS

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

### -ManifestPath

The CSV manifest written by `Compare-DropboxLocalCopy`.

```yaml
Type: String
Parameter Sets: (All)
Aliases:

Required: True
Position: 0
Default value: None
Accept pipeline input: False
Accept wildcard characters: False
```

### -Status

The matched statuses to delete. Defaults to MatchedCurrent and MatchedElsewhere: Dropbox holds those as current files, which do not expire. MatchedRevision and MatchedDeletedRevision are opt-in, because Dropbox deletes old versions after your plan's version-history period. Other statuses are rejected.

```yaml
Type: LocalCopyStatus[]
Parameter Sets: (All)
Aliases:
Accepted values: MatchedCurrent, MatchedElsewhere, MatchedRevision, MatchedDeletedRevision, Differs, NotInDropbox, Skipped, Error

Required: False
Position: Named
Default value: MatchedCurrent, MatchedElsewhere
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
Prompts you for confirmation before each delete. This is the default; use `-Confirm:$false` to skip the prompts.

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
Runs every check and reports what would be deleted, without deleting anything.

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

## OUTPUTS

### DbxProvider.Services.LocalCopy.LocalCopyRemoval

## NOTES

## RELATED LINKS

[Compare-DropboxLocalCopy](Compare-DropboxLocalCopy.md)
