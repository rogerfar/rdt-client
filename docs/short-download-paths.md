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
  flatten that torrent. Multi-file jobs keep a torrent directory and the internal
  directory hierarchy; overlong directory components and filenames can be
  shortened as described below.
- Archives, NZB downloads, and jobs without a known file inventory retain the
  original layout. Archive extraction into a shared category directory is not
  enabled by this change.

## Path budget and long filenames

New managed assignments use version 2 of the saved path plan. Each Windows
destination, including the configured mapped and aria2 destinations, is budgeted
to **at most 240 characters including the longest managed sidecar suffix**.
The `.rdt-owner` suffix takes 10 characters, leaving at most 230 for the complete
data-file path; `.aria2` takes six. These are full paths, including the drive or
share, root, category, directories and filename. Windows lengths use .NET's
UTF-16 string length.

For POSIX-style roots, version 2 planning also reserves **4,095 UTF-8 bytes for
the full path and 255 UTF-8 bytes per component**, including the longest managed
sidecar. A multibyte filename may fit by itself but require shortening to leave
space for `.rdt-owner`. The local, mapped and aria2 roots are each checked in
their corresponding units; a plan containing both Windows and POSIX roots must
satisfy both constraints. Filesystems with stricter limits may still reject a
path within these planning ceilings.

Directory and filename budgets are allocated together. When an unchanged
filename would consume all available space, the planner can shorten both the
torrent directory and the filename. It also allocates space for every known
nested parent and descendant instead of considering only the first file to
start. Files keep their extension. Shortened components include a hash-derived
identity suffix, and truncation retains complete Unicode scalars.

The plan saves provider-internal parent mappings in `DirectoryPaths`, so files
sharing a parent reuse the same assigned local directory. A shorter component
name does not flatten the torrent's hierarchy. Collision handling also reserves
parent directories needed by files that have not started yet.

The shorter ceiling applies to newly assigned version 2 plans. Existing version
1 plans retain their saved paths and their former budget of 259 characters
including managed sidecars. They are not renamed to satisfy the new ceiling.
For example, an existing 247-character ownership-marker path remains valid.
Valid saved version 2 assignments also remain unchanged. A saved version 2
assignment that exceeds the POSIX byte budget is rejected rather than silently
moved to another filename. Version 1 retains its earlier validation rules.

There is no promise that an arbitrary root or directory depth can fit. If the
configured roots, hierarchy and preserved extension leave no safe assignment,
the planner fails with an explicit error requiring a shorter root or shallower
layout. Unsupported download types continue to use their original path logic.

## Configured path validation

Updates to download roots and relevant layout settings are validated before
settings are written. Invalid values produce an HTTP 400 response with a field
error. Validation catches an accidental second drive path, such as
`C:\test-downloadsC:\Downloads`, as well as traversal, control characters and
invalid Windows directory components. Blank mapped and aria2 paths remain
supported and inherit the local download root when a new plan is created.
Validation uses the same effective values as the settings loader: a submitted
null Boolean becomes false, and a null downloader becomes its zero-valued enum
default. A null update therefore cannot bypass root validation by appearing to
leave the old layout setting unchanged. A rejected batch writes no settings.

Managed layouts require absolute roots. Legacy relative paths remain accepted
while these layout options are inactive, and unrelated settings edits do not
force a rewrite of untouched legacy paths. This is a syntax check: it does not
establish that a remote mapping refers to the correct storage or that the
downloader has access to it. It also does not repair a root already frozen in an
existing job's plan.

## Persistent assignment and import

Before starting a download, RDT-Client saves a local path plan in SQLite. It records
the local, mapped and aria2 roots, the optional torrent directory, and the filename
assigned to each download ID. Version 2 also records assigned nested parent paths.
Retries and restarts reuse this assignment even if global roots, the category or
the provider's display name subsequently change.

Where the provider supplies a reliable relative file path, that source identity
is retained on the download and copied into the saved assignment. Allocation
and qBittorrent file reporting use it rather than treating a basename or list
position as a file ID. For example, `Disc1/video.mkv` and `Disc2/video.mkv`
retain their separate parent directories. Case-distinct provider entries also
remain distinct, with local collision aliases where necessary.

Older plans can recover source identity from an unambiguous original link or
filename without changing their assigned destination. An ambiguous old plan
whose link no longer identifies its source cannot be reconstructed safely;
its frozen destination is retained and unresolved file-list entries keep the
provider path. New ambiguous managed assignments fail before file creation.
In particular, RealDebrid's separate link array is not matched to file inventory
by position. Duplicate-name support requires reliable identity from the provider;
it is not claimed for ambiguous link-only inventories.

For a flat download the qBittorrent API reports the file as `content_path` and the
category directory as `save_path`. File listings, torrent properties and completion
hooks use the same saved assignment. `%F` identifies the file for a flat job;
`%D` and `%R` identify its category directory. For a job with a directory, `%F`
and `%D` identify that owned directory and `%R` identifies its category directory.

Aria2 receives the saved destination with automatic renaming and overwriting
disabled. Local and remote path mappings still need to refer to the same storage.
An empty **Aria2c Download Path** inherits the local download root when the plan
is created.

Managed aria2 downloads also request `continue=true`. The saved assignment lets
RDT reuse its owned destination when reconnecting to an existing aria2 job or
retrying it. Transfer continuation still uses aria2's existing session and
control-file mechanisms; this feature does not implement a new resume engine.
An RDT restart while aria2 remained active and a separate aria2 service restart
after `aria2.saveSession` were both exercised in the native tests described below.

## Collisions and cleanup

Each managed file has a small sibling `.rdt-owner` marker containing its download
ID. This marker must stay with the job while RDT-Client is managing it. Names are
reserved against other saved jobs, pending legacy directories, existing data,
aria2 control files and ownership markers. Collisions get a stable ID suffix.

For example, if an unrelated `Release.mkv` already exists in a flat download's
category, RDT can assign `Release~3f96aa67a2eb.mkv` to the new download instead.
The suffix depends on the job; this is an illustrative filename. RDT leaves the
existing file in place and records ownership of the newly assigned file. It does
not assume that an existing file belongs to a job just because the name matches.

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

A subsequent additive migration adds nullable `ProviderPath` to downloads.
It does not rewrite existing download records or path-plan JSON. New plans can
store source identity alongside their local assignment; old records remain
readable without it. The upgrade from the earlier path-plan schema is covered
by a real SQLite preservation test.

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

The first experimental build was exercised on Windows with AllDebrid and a real
aria2 process. A single-file Sonarr job and a multi-file Radarr job completed
automatic download, import and cleanup. A separate multi-file Sonarr job was
imported after a malformed mapped root was corrected and its saved plan was
repaired; that case is recorded as recovered, rather than an uninterrupted pass.

Native acceptance of experimental.2 also completed on 2026-11-28. The malformed
mapped-path input was rejected without replacing the previous valid setting.
A multi-file Sonarr job used a longest observed sidecar path of 240 characters,
survived an RDT restart while aria2 continued, then imported and cleaned up. A
genuine single-file collision test preserved an unrelated file's SHA-256 during
download and after owned-file cleanup. A separate Radarr job continued after a
saved-session aria2 service restart and completed import and cleanup. The Radarr
job's file count was not verified, so it does not establish flat Radarr behavior.

On 2026-11-29 the same tested experimental.2 application payload was deployed
as the existing production Windows service, after an offline installation and
database backup. All 510 payload files were verified against their SHA-256
manifest after installation; the existing configuration and database matched the
backup before startup. The service started with its existing production database
and the new settings were enabled. A previously problematic multi-file release
completed through the normal Sonarr integration, with shortened local paths and
successful import/cleanup reported by the operator.

Radarr end-to-end operation was already exercised with the same application
build in the isolated Windows environment. On 2026-11-29 the operator also
confirmed a successful Radarr transfer in production, including automatic
library import, removal from the Radarr and RDT queues, download-directory
cleanup, and no reported errors. The exact Radarr version and torrent file
count were not recorded for this production run.

See [the validation record](short-download-paths-validation.md) for the exact
build, observations, automated results and remaining coverage limits. Native
Windows junction refusal, concurrent collision timing races, extreme leaf-name
shortening, other providers and the internal downloader remain outside the
completed native checks.

Those observations apply to the tested build and configuration. Cross-publishing
a later Windows executable on Linux does not establish that the later build has
passed native Windows tests. Generic aria2 error 16 alone does not establish that
every failure has a path-length cause.

The December review corrections to null settings, POSIX byte budgets and provider
file identity are newer than the experimental.2/RC1 application used in those
native tests. Their automated validation is recorded separately; the earlier
Windows results are not presented as native acceptance of the revised runtime.

Reference: [Microsoft's Windows path-length documentation](https://learn.microsoft.com/en-us/windows/win32/fileio/maximum-file-path-limitation).
