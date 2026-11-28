# Optional shorter local download paths

Long torrent display names can be repeated in the local directory and filename.
An indexer prefix can add further length. On Windows, the resulting destination
and aria2 control-file path can exceed the limits supported by a downloader even
when the operating system's long-path registry setting is enabled.

This change adds two independent settings under **Download Client**:

| Setting | Default | Opt-in behavior |
| --- | --- | --- |
| Create subfolder for single-file downloads | Enabled | Disable to put an eligible single-file download directly in its category directory. |
| Strip indexer prefix from local paths | Disabled | Enable to remove a leading `www.UIndex.org - ` or `UIndex.org - ` prefix, allowing variable whitespace, from the local directory and filename. |

The original provider display name and file metadata are preserved. Other prefixes
are not guessed or removed. A category directory such as `tv-sonarr` or `radarr`
is retained.

For a known single-file torrent, a destination such as
`M:\D\tv-sonarr\www.UIndex.org    -    Release.Name\Release.Name.mkv`
can become `M:\D\tv-sonarr\Release.Name.mkv`.

## Scope and compatibility

- Options are captured when a torrent is added. Existing queued and active jobs
  continue using their original layout. Re-adding a job uses the current options.
- Eligible downloaders are the internal downloader and aria2. Symlink and
  Download Station workflows retain their existing layout.
- A flat download requires a known inventory containing exactly one file and
  exactly one download. Selecting one file from a multi-file torrent does not
  flatten that torrent. Multi-file jobs keep their directory and internal paths.
- Archives, NZB downloads, and jobs without a known file inventory retain the
  original layout. Archive extraction into a shared category directory is not
  enabled by this change.
- The Windows path budget includes the ownership marker and aria2 control suffix.
  Overlong names are shortened with an identity suffix while retaining the
  extension. An impossible path budget fails with an explicit error requiring a
  shorter configured root.

## Persistent assignment and import

Before starting a download, RDT-Client saves a local path plan in SQLite. It records
the local, mapped and aria2 roots, the optional torrent directory, and the filename
assigned to each download ID. Retries and restarts reuse this assignment even if
global roots, the category or the provider's display name subsequently change.

For a flat download the qBittorrent API reports the file as `content_path` and the
category directory as `save_path`. File listings, torrent properties and completion
hooks use the same saved assignment. `%F` identifies the file for a flat job;
`%D` and `%R` identify its category directory. For a job with a directory, `%F`
and `%D` identify that owned directory and `%R` identifies its category directory.

Aria2 receives the saved destination with automatic renaming and overwriting
disabled. Local and remote path mappings still need to refer to the same storage.
An empty **Aria2c Download Path** inherits the local download root when the plan
is created.

## Collisions and cleanup

Each managed file has a small sibling `.rdt-owner` marker containing its download
ID. This marker must stay with the job while RDT-Client is managing it. Names are
reserved against other saved jobs, pending legacy directories, existing data,
aria2 control files and ownership markers. Collisions get a stable ID suffix.

Cleanup checks ownership and deletes only assigned data and known control files.
It never recursively deletes a managed category or torrent directory. Empty
subdirectories may be removed, while unrelated files remain. Symbolic links and
junctions at the category root or within a managed path cause preparation and
cleanup to refuse the operation.
A missing or foreign ownership marker does not authorize deletion of existing
data. Failed cleanup retains the database assignment for investigation/retry.

## Migration and rollback

The SQLite migration adds `LocalPathOptions` (default `0`) and nullable
`LocalPathPlan` to torrents. Existing records receive legacy behavior. The model
snapshot and real SQLite upgrade/round-trip tests are included.

An experimental build should first run in a separate directory, with a fresh
database, separate download directory, and a different listening port. Do not
point an experimental instance at an active production database. Once a database
has been upgraded, rolling back an installation requires restoring its matching
pre-upgrade database backup as well as its application files.

## Validation and limits

Regression tests exercise filename assignment, Windows path length, collisions
including control files, frozen settings, provider inventory changes, retries,
cleanup ownership, qBittorrent paths, completion hooks, and real SQLite migrations.
Real filesystem symlink refusal is tested on Linux. Those tests explicitly skip
on Windows because symlink creation privileges vary; Windows junction behavior
still needs a native test. The CI workflow includes a focused Windows job.

Cross-publishing a Windows executable on Linux is a build check, not a native
Windows run. A real Windows/aria2 download followed by Sonarr or Radarr import is
still required before replacing a production installation. Generic aria2 error
16 alone does not establish that every failure has a path-length cause.

Reference: [Microsoft's Windows path-length documentation](https://learn.microsoft.com/en-us/windows/win32/fileio/maximum-file-path-limitation).
