# Short local paths: validation record

This record separates automated checks, operator-reported Windows acceptance
tests and work that still needs validation. A successful test of one provider,
downloader or layout is not treated as a test of every supported configuration.

## Experimental.1 build and environment

The first Windows acceptance session took place on **2026-11-28** using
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
The isolated tests did not use the production database.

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

## Experimental.2 implementation and build validation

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

The tested experimental.2 source is
[`3dd27fc4d9f9bb7766b99cfe19d6733f50f81238`](https://github.com/tazttv/rdt-client/commit/3dd27fc4d9f9bb7766b99cfe19d6733f50f81238).
Its Windows x64 package has SHA-256
`284c8d2a20fbcc6a1bc32b2cd13df6c2a50f7c95221275c4bafefbb9271db174`.
Later documentation changes do not change the identity of that tested binary.

### Automated results

The full suite was run on Linux during preparation of experimental.2 on
2026-11-28. These are the recorded build-validation results; updating this
acceptance report did not run the suite again:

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

Recorded build log/report names were `dotnet-test-experimental2-full.log`,
`experimental2-full_*.trx`, `npm-build-experimental2-settings.log` and
`dotnet-publish-experimental2-win-x64.log`. These names identify the original
build run; they are not links to artifacts published in this repository.

## Native Windows acceptance results for experimental.2

The operator completed this session on **2026-11-28**, using the experimental.2
source and package identified above, AllDebrid and the existing aria2 service.
The stopped experimental.1 test database was copied into the separate
experimental.2 installation. Startup succeeded with production RDT stopped.
This exercised reuse of the test database and its saved configuration; it was
not an upgrade of the production database.

| Case | Observed result | Classification |
| --- | --- | --- |
| Imported experimental.1 test database | The separate experimental.2 instance started successfully from the copied test database. | Native startup/test-database compatibility passed |
| Malformed mapped root | The settings UI rejected the value with a specific error. Reloading showed the previous valid value. | Validation and preservation of the previous setting passed |
| Sonarr multi-file download with RDT restart | The longest observed sidecar path was 240 characters. RDT was restarted at 12% while aria2 stayed active; the job showed 22% afterward. The episode imported, both queue entries disappeared and the category was empty. | Native path budgeting, reconnection, import and cleanup passed |
| Manual single-file collision and cleanup | RDT assigned a suffixed filename beside a 37-byte unrelated sentinel. The sentinel's hash remained unchanged during download and after RDT deleted its owned files. | Native collision avoidance and owned-file cleanup passed |
| Radarr download with aria2 restart | `aria2.saveSession` returned `OK` at 11%. The aria2 service was restarted while RDT stayed active. The service returned to Running and the download continued to 24%; final import and cleanup were confirmed by the operator. | Saved-session continuation, import and cleanup passed; file count not verified |

### Malformed mapped-path rejection

The operator entered the same malformed form that had caused the first session's
recovery:

```text
C:\RdtClient-PathTest\test-downloadsC:\Downloads
```

The experimental.2 UI displayed the field-specific validation error. After a
reload the previous correct mapped path was still present. This is the native
observation supporting rejection before persistence; the HTTP 400 response is
also covered by the controller tests described above.

### Sonarr multi-file download and RDT restart

PowerShell reported these full-path lengths during the download:

| Path | Reported length |
| --- | ---: |
| Torrent directory | 136 |
| Video file | 226 |
| Video `.aria2` control file | 232 |
| Video `.rdt-owner` marker | 236 |
| `.nfo.rdt-owner` marker | 240 |

The operator stopped and restarted RDT when the job showed 12%, leaving aria2
running. After RDT restarted, the job showed 22%. The episode later appeared in
the Sonarr library, disappeared from both the RDT list and Sonarr queue, and a
recursive category listing returned no entries.

This checks RDT's reconnection and tracking across its own process restart while
aria2 continues transferring. It does not represent stopping and resuming the
aria2 process; that separate case is described below. No manual plan repair was
required for this Sonarr test.

### Genuine single-file collision and owned-file cleanup

For a torrent containing one file, the operator placed a **37-byte unowned
sentinel** at the filename the flat download would otherwise use. RDT selected
a stable alternative with the suffix `~3f96aa67a2eb`. The original sentinel
remained at its original path.

The sentinel's SHA-256 was checked before, during and after owned-file cleanup:

```text
2B068898480BBD17EB7023823499C11A7C6410C8F18EA489C87B725630001F80
```

The hash remained unchanged. After the new download completed, the operator
copied the completed media to a separate library location and verified matching
source/destination SHA-256 hashes. RDT then deleted its owned test download and
associated files; only the unrelated sentinel remained in the test location.
The operator subsequently removed that sentinel manually.

This is evidence of real filename collision handling and the ownership boundary
for cleanup. The separate library copy was a manually verified copy, not a
Sonarr or Radarr import test. The sentinel existed before the download started;
this case does not exercise a simultaneous race between separate writers.

### Radarr download and aria2 service restart

At 11% progress, `aria2.saveSession` returned `OK`. The operator used
`Restart-Service aria2` while leaving RDT running. The aria2 service returned to
`Running`, and the job was observed continuing at 24%. The operator later
confirmed completion, appearance in the movie library, and removal from the
RDT and Radarr queues with cleanup completed.

The torrent's file count was not recorded, so this is not classified as a
single-file or flat Radarr test. The observed continuation uses aria2's existing
saved-session/resume capabilities. It demonstrates compatibility of the saved
local paths with that workflow, rather than a new resume implementation in this
feature.

## Production deployment and validation (2026-11-29)

Following the isolated Windows acceptance tests, the operator deployed the same
experimental.2 runtime as the existing production Windows service. The RC1
deployment bundle repackaged the tested application; it did not introduce new
runtime code. The runtime source remains
[`3dd27fc4d9f9bb7766b99cfe19d6733f50f81238`](https://github.com/tazttv/rdt-client/commit/3dd27fc4d9f9bb7766b99cfe19d6733f50f81238).

### Deployment and database compatibility

- The existing service was stopped for a full installation backup. The
  production database and its backup had matching SHA-256 hashes.
- Before deployment, the bundled executable matched the executable used in
  the isolated Windows acceptance tests.
- All **510/510 application payload files** passed SHA-256 verification after
  copying into the production installation. The copy reported zero failed
  files and zero mismatches. Existing extra files were retained deliberately.
- The production application settings and SQLite database matched their
  backed-up counterparts before startup.
- The existing Windows service started successfully and its HTTP port was
  reachable. The operator opened the settings UI, confirmed the new settings
  were present, retained the existing download roots and enabled the managed
  layout. The existing production database was used, not the experimental
  database. This verifies operational startup/compatibility, rather than a
  separate inspection of the migrated schema.
- The existing aria2 service and normal Sonarr/Radarr client configuration
  were retained. No service reinstallation was necessary.

### Production Sonarr regression case

The operator submitted a previously problematic multi-file release through
the normal production Sonarr client. The release had historically failed to
start with aria2 error 16. In the new production installation it started
successfully, transferred at approximately 7.1 MB/s at the observed point,
and used its normal category under the production download root.

The local torrent directory no longer contained the recognized indexer prefix
and was shortened with an identity suffix. The media filename remained intact.

| Observed production path | Length (UTF-16 characters) |
| --- | ---: |
| Torrent directory | 106 |
| Video file | 226 |
| Video `.aria2` control file | 232 |
| Video `.rdt-owner` marker | 236 |

The operator subsequently confirmed successful completion, Sonarr import and
cleanup. No error 16 was observed at the new download's start. These are
operator-reported production observations supported by the path listing and
service/copy results, not an instrumented benchmark or proof that all previous
error-16 failures had the same cause.

### Production Radarr end-to-end (2026-11-29)

Radarr automatic import and cleanup were already exercised successfully on
Windows using this runtime in the isolated experimental.2 environment,
including an aria2 saved-session restart.

Following production deployment, the operator initiated a separate download
through the normal Radarr client and confirmed on 2026-11-29 that the final
acceptance checks were all successful:

| Production acceptance check | Result (operator confirmation) |
| --- | --- |
| Download through Radarr, RDT-Client and aria2 | Pass |
| Automatic import into the Radarr library | Pass |
| Removal from the Radarr queue and RDT list | Pass |
| Cleanup of the production Radarr download directory | Pass |
| No reported errors during this workflow | Pass |

This is a distinct production acceptance run, not an inference from Sonarr
or a repetition of the isolated Radarr test. The exact Radarr version, torrent
file count, per-file path lengths, and raw logs were not recorded for this run;
it is not claimed as a verified Radarr 7.x or flat single-file test.

Both normal Sonarr and Radarr download/import/cleanup workflows have now been
confirmed in the operator's production Windows service installation with
AllDebrid and aria2. No new runtime build was introduced.

The production service is now using the fork. The upstream PR is still under
review; the deployment does not establish that the change is available in an
official upstream release. The offline backup remains the rollback point.

## Review corrections and upstream synchronization (2026-12-12)

The three findings in the [December 10 review](https://github.com/rogerfar/rdt-client/pull/1068#pullrequestreview-6287940366)
were reproduced before changing the implementation. These corrections are newer
than the experimental.2/RC1 runtime used in the native acceptance sessions above.

| Review finding | Correction | Added regression cases |
| --- | --- | ---: |
| Null layout settings could pass validation as unchanged but load as defaults | Apply the loader's null-to-false Boolean and null-to-zero enum semantics before validating the effective batch. SQLite tests verify rejection without database/cache changes, duplicate-key precedence and valid resets. | 11 |
| POSIX multibyte names could exceed byte limits after adding sidecars | Budget every POSIX root and component in UTF-8 bytes alongside Windows UTF-16 limits; shorten whole Unicode scalars, retain extensions, and reserve control-file space. | 16 |
| Duplicate basenames lost their provider parents and API reporting differed from allocation | Persist nullable provider-relative identity on each download and in its saved assignment; use exact identity for allocation, file reporting and refreshed-link matching. | 23 |

All **50 added review regression cases passed**. The pre-fix reproductions
included seven failures in the null-setting cases, twelve failures among the
first fourteen POSIX cases, and all three initial provider-identity cases.
Those failing runs were followed by passing runs after each corresponding fix;
the two additional POSIX cases and expanded identity cases were added afterward.

### Concrete regression coverage

- The reported filename of 81 `中` characters plus `.mkv` is 247 UTF-8 bytes,
  while its unshortened ownership-marker component would require 257 bytes.
  The new test allocates a shorter name, creates and reads the marker on a real
  Linux filesystem, then removes only its owned files.
- POSIX cases cover each root role, a 3,856-byte root, joint wrapper/parent/leaf
  allocation, supplementary Unicode characters, a Unicode extension, occupied
  data/control paths, valid frozen version 2 assignments and invalid saved
  version 2 byte lengths. Version 1 keeps its previous character-based rules.
- Provider tests cover `Disc1/video.mkv` and `Disc2/video.mkv`, case-distinct
  entries, reordered inventory, partially assigned jobs, shortened destinations
  and older frozen plans. A nested AllDebrid response is exercised through
  download creation, SQLite reload, saved-plan allocation, mapped aria2 paths,
  qBittorrent reporting, reset/link-change persistence and owned cleanup while
  retaining an unrelated sentinel. Separate matcher and service-boundary tests
  exercise refreshed-link selection.
- A real SQLite migration starts at the earlier path-plan schema, adds nullable
  `Downloads.ProviderPath`, and verifies that the old download and serialized
  plan remain intact. The current model has no pending migration changes.
- Managed downloads with known identity refuse an unidentified replacement link
  or whole-torrent ZIP. The same service-boundary tests preserve legacy matching
  for jobs without a managed plan or known identity.

There are deliberate identity limits: an old ambiguous plan with duplicate
basenames and no usable link correlation cannot safely reconstruct its source.
Its destination stays frozen and unresolved API entries retain the provider
path. RealDebrid's separate link array is not matched to inventory by position;
ambiguous new managed assignments fail instead of guessing. Premiumize's existing
empty-inventory behavior still uses the legacy layout. These are not claims of
native acceptance across all providers.

### Full-suite results

The previous PR head was tested again before applying the fixes. The three fixes
were then tested together on that .NET 10 base, and separately after integrating
upstream [`v2.0.144`](https://github.com/rogerfar/rdt-client/releases/tag/v2.0.144)
at `be0d440ac379257da599996f4b04064a70bb0758`.

| Source configuration | Passed | Failed | Total |
| --- | ---: | ---: | ---: |
| Previous PR head `b92d63c`, .NET 10 | 470 | 4 | 474 |
| All three review corrections on the same .NET 10 base | 520 | 4 | 524 |
| Unmodified upstream v2.0.144, .NET 11 | 327 | 4 | 331 |
| Corrected feature integrated with v2.0.144, .NET 11 | **545** | **4** | **549** |

No cases were skipped in these Linux runs. The integrated .NET 11 result is
506 passed / 4 failed in the service project and 39 passed / 0 failed in the web
project. All **218 feature-added cases** pass, comprising the earlier 168 cases
and the 50 review regressions.

Every full run reports the same four `BindIpAddressHelperTest` failures listed
in the experimental.1 section: `NetworkInformationException: Operation not
permitted` during network-interface enumeration in this environment. No new
failures appeared. These results are not described as an entirely green suite
or as a completed GitHub Actions run.

Recorded logs are `review-baseline-tests.log`, `review-combined10.log`,
`review-upstream144-baseline-no-telemetry.log` and `review-combined11.log`, with
separate TRX reports for the service and web projects. They identify the local
verification runs and are not links to artifacts uploaded to this repository.

### Current upstream and build scope

The branch incorporates v2.0.144, including its .NET/EF Core 11 and dependency
updates. The existing path-plan and new provider-identity migrations were tested
under EF Core 11. The focused Windows workflow now uses .NET 11 and includes the
new POSIX, identity, persistence and retry regression classes.

The successful .NET 11 verification used SDK **11.0.101**, runtime **11.0.1**,
and the documented `DOTNET_CLI_TELEMETRY_OPTOUT=1`. An initial invocation without
that opt-out was blocked by the execution environment during SDK telemetry;
it produced no test results. The completed runs above used telemetry disabled.
The .NET 10 comparison used SDK 10.0.404. Existing nullable-reference warnings
remain, as does upstream's obsolete `UseDefaultCredentials` warning after its
Downloader library upgrade. Under EF Core 11, five calls to
`ExecuteSqlInterpolatedAsync` in the path-plan/provider-identity SQLite tests
also emit obsolete-API warnings; those tests still pass. These warnings are not
represented as a warning-free build.

The Angular production build passed with Node 24.24.0 and npm 11.21.3. A Windows
x64 self-contained Release cross-publish also passed under .NET 11.0.101. The
output has an x64 Windows apphost, bundled 11.0.1 runtimes and the newly built
Angular assets. This is build/package inspection on Linux, not Windows execution.
The corresponding logs are `review-angular-build.log` and
`review-publish-win-x64.log`.

Updating source and CI does not upgrade the operator's installed RC1. The revised
runtime has not been through a new native Windows download/import/cleanup
session, and the previously recorded native results continue to belong to
experimental.2. No new release tag or production installation was created.

## Remaining coverage limits

- The live session used AllDebrid and aria2 only. Other providers and the internal
  downloader were not exercised in native Windows acceptance testing.
- Sonarr single-file and Radarr multi-file automatic flows passed in
  experimental.1. Its Sonarr multi-file case needed configuration recovery;
  the later experimental.2 Sonarr multi-file case completed without that repair.
  No live Radarr case establishes genuine single-file/flat behavior.
- The RDT process restart and saved-session aria2 service restart described
  above were exercised natively. Concurrent collision timing races and native
  Windows junction refusal remain unverified. Automated tests are separate
  evidence from those native checks.
- Native paths reached the new 240-character sidecar ceiling. Extreme leaf
  filenames requiring simultaneous directory and filename shortening were
  covered by automated cases, not by a native acceptance transfer.
- Startup with the existing production database and separate Sonarr and Radarr
  end-to-end transfers were subsequently confirmed in production. A live
  rollback rehearsal and prolonged production soak test have not been recorded.
  The exact Radarr version in the production run is unverified.
- Queue removal, library appearance and directory listings were checked. Hashes
  were checked for the collision sentinel and one manual media copy. Media
  playback and a sustained performance benchmark were not recorded.
- Original aria2 error 16 messages were generic. These tests do not prove that
  every historical download failure was caused by path length.

For the feature's scope, ownership rules and rollback behavior, see
[Optional shorter local download paths](short-download-paths.md).
