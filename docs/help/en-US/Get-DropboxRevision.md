---
external help file: DbxProvider.dll-Help.xml
Module Name: DbxProvider
online version:
schema: 2.0.0
---

# Get-DropboxRevision

## SYNOPSIS

Lists historical revisions of a Dropbox file.

## SYNTAX

```
Get-DropboxRevision [-Path] <String> [-Limit <Int32>] [-Mode <RevisionListMode>] [-DriveName <String>]
 [-ProgressAction <ActionPreference>] [<CommonParameters>]
```

## DESCRIPTION

Returns up to `-Limit` revisions for a file, newest first, as
`DropboxRevision` objects. Each revision exposes its `Rev` ID,
which is the value passed to `Restore-DropboxRevision` to roll back,
or to `Invoke-DropboxDownload -Rev` to read that version without
restoring it. By default only revisions written at the file's current
path are listed; use `-Mode Id` to follow the file across moves and
renames.

## EXAMPLES


### Example 1
```powershell
PS> Get-DropboxRevision -Path "/notes.txt"
```

Shows the 10 most recent revisions of ``/notes.txt``.

### Example 2
```powershell
PS> Get-DropboxRevision -Path "/notes.txt" -Limit 50 | Format-Table Rev, ServerModified, Size
```

Lists up to 50 revisions in a compact table.

### Example 3
```powershell
PS> Get-DropboxRevision -Path "/Photos/2003/img.jpg" -Mode Id -Limit 100
```

Lists up to 100 revisions, including those written before the file was moved into ``/Photos/2003``.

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
Default value: None
Accept pipeline input: False
Accept wildcard characters: False
```

### -Limit

Maximum number of revisions to return, from 1 to 100 (the Dropbox API limit). Defaults to 10.

```yaml
Type: Int32
Parameter Sets: (All)
Aliases:

Required: False
Position: Named
Default value: None
Accept pipeline input: False
Accept wildcard characters: False
```

### -Mode

How to find the file's history. ``Path`` (the default) lists only revisions written at the current path.
``Id`` follows the file across moves and renames, so it also returns versions from before the file reached its current folder.
For a deleted file, which has no id, ``Id`` falls back to path history. A folder has no revisions and is rejected.

```yaml
Type: RevisionListMode
Parameter Sets: (All)
Aliases:
Accepted values: Path, Id

Required: False
Position: Named
Default value: Path
Accept pipeline input: False
Accept wildcard characters: False
```

### -Path

Dropbox path of the file whose revisions to list. Accepts pipeline input by value or by the ``FullName`` property.

```yaml
Type: String
Parameter Sets: (All)
Aliases: FullName

Required: True
Position: 0
Default value: None
Accept pipeline input: True (ByPropertyName, ByValue)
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

### CommonParameters
This cmdlet supports the common parameters: -Debug, -ErrorAction, -ErrorVariable, -InformationAction, -InformationVariable, -OutVariable, -OutBuffer, -PipelineVariable, -Verbose, -WarningAction, and -WarningVariable. For more information, see [about_CommonParameters](http://go.microsoft.com/fwlink/?LinkID=113216).

## INPUTS

### System.String

## OUTPUTS

### IntelliTect.Dropbox.DropboxRevision

## NOTES

## RELATED LINKS
