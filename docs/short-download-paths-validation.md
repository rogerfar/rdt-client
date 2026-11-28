# Short local paths: validation record

This record separates automated checks, operator-reported Windows acceptance
tests and work that still needs validation. A successful test of one provider,
downloader or layout is not treated as a test of every supported configuration.

## Tested build and environment

The Windows acceptance session took place on **2026-11-28** using
`2.0.143-localpaths.experimental.1`, an unofficial Windows x64 self-contained
build based on upstream `v2.0.143`.

| Item | Recorded configuration |
| --- | --- |
| Upstream base | `a669bd3677d07d631fe09557fab425590cfa7a8e` |
| Published source commit | `322a22458a1e7ee852a9de4096bfd72efaefd2ed` on `fix/windows-short-download-paths` |
| Build host | Linux x64; .NET SDK 10.0.404; Windows x64 target |
| Acceptance host | Windows; exact Windows, aria2, Sonarr and Radarr versions were not recorded |
| Debrid provider | AllDebrid |
| Downloader | The operator's existing aria2 service |
| RDT instance | Separate application directory, fresh test database and port 6501 |
| Download root | A separate `test-downloads` directory, outside the production download root |
| Optional layout settings | Single-file subfolders disabled; recognized indexer-prefix stripping enabled |
| Aria2 download path | Empty, inheriting the local root |
| Integration test categories | `tv-sonarr-test` and `radarr-test` |

The production RDT instance was stopped during acceptance testing. Separate test
clients and a test tag routed selected Sonarr/Radarr jobs to the test instance.
At the end of the session the operator reported stopping the test instance and
restoring the production service and normal download clients.

The observations below come from the operator's PowerShell listings and UI
confirmations. Full paths, account details and media release names are omitted
where they are not needed to describe the result. Path lengths are **the values
reported in the supplied PowerShell output**, not measurements recreated from
redacted example paths.

## Windows acceptance results for experimental.1

| Case | Observed result | Classification |
| --- | --- | --- |
| Manual multi-file TV download | All three files completed. The recognized indexer prefix was absent from the assigned directory. The directory was shortened with an identity suffix; the video filename remained intact. | Download/layout passed |
| Manual single-file TV download | The video was written directly under the configured download root, with no torrent subfolder. The `.aria2` file disappeared on completion. The job left the RDT list, while the video and ownership marker remained. | Download/layout passed; delete-files cleanup was not exercised |
| Sonarr multi-file TV download | Download completed. Initial import failed because of a malformed mapped root. Import and cleanup completed after the setting and one saved plan were repaired. | Recovered import; not an uninterrupted end-to-end pass |
| Sonarr single-file TV download | Sonarr submitted the job; aria2 downloaded into the category root; Sonarr imported the episode. The job left both queues, and the test category contained no remaining entries. | Automatic download/import/cleanup passed |
| Radarr multi-file movie download | Radarr submitted the job; aria2 downloaded into the torrent directory; Radarr imported the movie. The job left both queues, and the test category contained no remaining entries. | Automatic download/import/cleanup passed |

### Manual multi-file download

The test retained a torrent directory because the inventory contained three
files. The completed video was **4,399,804,555 bytes**. Its `.nfo` companion was
1,299 bytes, and a text companion was 127 bytes. Each assigned file had a
32-byte `.rdt-owner` marker.

Reported path lengths were 233 for the video, 239 for its in-progress `.aria2`
file, 243 for its ownership marker and 247 for the `.nfo` ownership marker.
These observations show that this build shortened the torrent directory while
preserving the video filename. They do not establish behavior for a filename
that alone consumes the available budget.

The completed files in this separate category were retained during the later
integration tests. Listings after Sonarr and Radarr cleanup showed the same six
filenames and byte lengths. This checks the observed cleanup boundary; file
hashes and media playback were not checked.

### Manual single-file download

PowerShell reported `NoSubfolder: True` and path lengths of 109 for the media
file, 115 for its `.aria2` control file and 119 for its ownership marker. The
completed video was **2,182,129,982 bytes**.

The configured manual completion action removed the RDT record without deleting
the downloaded video and its marker. This is recorded separately from the
integration cleanup tests below. Removal from the UI alone is not evidence that
data files were deleted.

### Recovered Sonarr multi-file import

The multi-file job downloaded successfully. PowerShell reported a video path
length of 233 and a longest observed ownership-marker path of 247.

The first import attempt used a malformed mapped root of this form:

```text
C:\RdtClient-PathTest\test-downloadsC:\Downloads
```

The new value had been pasted alongside the old value. The first experimental
build accepted it, and the local path plan saved that mapped root. Updating the
global setting did not rewrite the plan already assigned to this job.

With the test app stopped, the test database was backed up and the mapped root
in exactly one job's saved plan was repaired. After restart and a later Sonarr
poll, the episode appeared in the series library, the job disappeared from the
RDT and Sonarr queues, and `tv-sonarr-test` contained no remaining entries.

This case demonstrates successful import and cleanup **after manual recovery**.
It exposed a settings-validation gap and also confirmed that assigned roots
remain frozen when global settings change. The recovery is not a recommended
routine database-editing workflow. No second download or manual media import was
reported. Restarting a completed job does not establish recovery of an active
aria2 transfer.

### Clean Sonarr single-file import

A new one-file job was submitted through the Sonarr test client after the mapped
root had been corrected. PowerShell reported `NoSubfolder: True`: the video was
directly inside `tv-sonarr-test`, with reported path lengths of 126 for the media,
132 for `.aria2` and 136 for `.rdt-owner`.

The operator confirmed that the completed episode appeared in the series
library and disappeared from both queues. A recursive listing of the test
category returned no entries. No database repair or manual import was needed
for this case.

### Clean Radarr multi-file import

A new three-file 1080p movie job was submitted through the Radarr test client.
It retained a torrent directory. The reported path lengths were 202 for the
video, 208 for `.aria2`, 212 for the video ownership marker and 216 for the
`.nfo` ownership marker.

The operator confirmed that the movie appeared in the movie library and
disappeared from both queues. A recursive listing of `radarr-test` returned no
entries. No database repair or manual import was needed. The earlier multi-file
test's six retained files were still listed with their original byte lengths.

## Automated results for experimental.1

The following results belong to the original experimental.1 source tree and are
retained for comparison with later builds.

| Suite | Passed | Failed | Total |
| --- | ---: | ---: | ---: |
| Service tests with the patch | 362 | 4 | 366 |
| Web tests with the patch | 37 | 0 | 37 |
| Combined | 399 | 4 | 403 |
| Unmodified-base service tests | 265 | 4 | 269 |
| Unmodified-base web tests | 37 | 0 | 37 |

All **97 added test cases** passed: 76 local-path helper cases, 11 integration
cases, five SQLite cases and five aria2 request cases.

The same four `BindIpAddressHelperTest` cases failed in both the patched and
unmodified trees:

- `IsLocalUnicastAddress_WithPublicIp_ReturnsFalse`
- `TryResolve_WhenEnabledWithLocalInterfaceIp_ReturnsAddress`
- `TryResolve_WhenEnabledWithLoopback_ReturnsLoopback`
- `TryResolve_WhenEnabledWithNonLocalIp_ReturnsNull`

They raised `NetworkInformationException: Operation not permitted` while
enumerating network interfaces in the Linux execution environment. The suite
therefore was not entirely green; there were no additional failures relative
to the recorded baseline.

SQLite migration and saved-plan round trips used real in-memory SQLite.
The model check found no pending model changes. Four real-filesystem symlink
tests ran on Linux. Tests requiring symlink creation are explicitly skipped on
Windows; native Windows junction behavior was not verified in this session.

The aria2 boundary tests exercised actual Aria2NET JSON-RPC serialization through
an in-memory HTTP handler. They did not start an aria2 process; that boundary was
covered separately by the operator's live downloads above.

The Angular production build, .NET build and Windows x64 self-contained publish
completed successfully. The pre-existing SharpCompress 0.42.1 dependency warning
was not changed by this feature. The configured Windows CI job is not treated
here as evidence of a completed remote run.

## Experimental.2 validation status

The experimental.2 implementation adds joint budgeting for torrent directories,
nested parents and filenames. New assignments use a version 2 plan with saved
`DirectoryPaths` mappings. The Windows ceiling is 240 characters **including**
managed sidecars, leaving at most 230 characters for the complete data-file path.
Existing version 1 plans retain their frozen assignments and 259-character
sidecar-inclusive budget; the upgrade does not move existing downloads to meet
the new ceiling.

Download-root and relevant layout-setting updates now undergo validation before
any settings are written. Malformed values such as two pasted Windows drive
paths produce a field-specific HTTP 400 response. This is syntax validation,
not a test of filesystem access or mapping correctness. Existing frozen plans
are not silently repaired.

These statements describe the implemented candidate behavior. Candidate source
is on [`fix/windows-short-download-paths`](https://github.com/tazttv/rdt-client/tree/fix/windows-short-download-paths).
For an exact build, use its recorded source commit and source-input manifest
rather than the branch's moving head.

### Automated results

The full suite was rerun on Linux on 2026-11-28:

| Suite | Passed | Failed | Total |
| --- | ---: | ---: | ---: |
| Service tests | 431 | 4 | 435 |
| Web tests | 39 | 0 | 39 |
| Combined | 470 | 4 | 474 |

Experimental.2 adds **71 passing cases**: 17 long-path regression cases, 52
settings-validation/service cases and two settings-controller cases. Together
with the 97 cases introduced in experimental.1, all **168 added cases passed**
in this full run. The four failures are the same `BindIpAddressHelperTest` cases
listed above, with the same `NetworkInformationException: Operation not
permitted` while enumerating network interfaces. No additional failure was
observed against the recorded unmodified-base run; the full suite still is not
reported as entirely green.

The added path regressions cover original destinations of 400 and 500
characters, joint directory/filename shortening, shared nested parents,
case-insensitive directory collisions, a short wrapper that needs a collision
suffix, late-added parents colliding with assigned files, longest mapped/aria2
root budgeting and Unicode truncation. They also check sidecar collisions,
restoration of a version 1 plan at its 259-character ownership-marker boundary,
saved-plan retry/restart behavior, sibling-preserving cleanup and an impossible
budget failing before filesystem changes.

Settings tests exercise malformed roots, optional blank roots, legacy relative
paths, enabling the managed layout, validation of an entire update before
persisting values, and the settings endpoint's HTTP 400 response. The Angular
production build completed successfully.

The Windows x64 self-contained Release cross-publish also completed successfully,
using .NET SDK 10.0.404 and runtime 10.0.15. The pre-existing SharpCompress 0.42.1
NU1902 dependency warning remains; dependency versions were not changed by this
feature. Cross-publishing is a build check, not native execution.

The full-run evidence is retained as `dotnet-test-experimental2-full.log` and
the `experimental2-full_*.trx` reports. Build logs are
`npm-build-experimental2-settings.log` and
`dotnet-publish-experimental2-win-x64.log`.

**No experimental.2 native Windows acceptance result is recorded yet.** The
experimental.1 live results above must not be copied as a pass for the new binary.

## Remaining coverage limits

- The live session used AllDebrid and aria2 only. Other providers and the internal
  downloader were not exercised in native Windows acceptance testing.
- Sonarr single-file and Radarr multi-file automatic flows were tested. Radarr
  single-file import was not tested live. The Sonarr multi-file case required
  recovery from the configuration error described above.
- Native interruption and resumption of an active transfer, real collision
  handling across simultaneously running jobs, and Windows junction refusal
  remain unverified by this operator session. Automated coverage should be
  reported separately from those live checks.
- Very long names requiring simultaneous directory and filename shortening were
  not part of the first native session.
- Queue removal, library appearance and directory listings were checked. File
  content hashes, media playback and a sustained performance benchmark were not.
- Original aria2 error 16 messages were generic. These tests do not prove that
  every historical download failure was caused by path length.

For the feature's scope, ownership rules and rollback behavior, see
[Optional shorter local download paths](short-download-paths.md).
