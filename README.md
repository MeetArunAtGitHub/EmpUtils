# Emp Utilities

Windows Forms troubleshooting tools for employee lookup, Qatch call analytics,
Qadence sessions, resources, and application logs. Targets .NET Framework 4.8
and C# 7.3; build with Visual Studio 2022 MSBuild.

## Build and validate

```powershell
& 'C:\Program Files\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\MSBuild.exe' EmpUtils.sln /p:Configuration=Release '/p:Platform=Any CPU' /m:1
& 'C:\Program Files\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\MSBuild.exe' Tests\EmpUtils.Validation\EmpUtils.Validation.csproj /p:Configuration=Release /m:1
& .\Tests\EmpUtils.Validation\bin\Release\EmpUtils.Validation.exe
```

The standalone regression harness uses injected fake query runners and synthetic
data. It checks query parameters, match modes, cancellation, and layout at two
window sizes without reading connection settings or connecting to databases.
Set `EMPUTILS_SCREENSHOTS` to an output folder to save layout previews. UI checks
require a Windows desktop session. Test outputs and restored packages are ignored
by Git.

Run `EmpUtils\bin\Release\EmpUtils.exe` with the other files in that build folder
and the locally configured connection settings. Do not publish connection secrets
or generated previews containing real employee data. The executable embeds a
multi-resolution icon; after changing builds, unpin the old taskbar shortcut and
pin the current executable.

## Page behavior

- Home: employee lookup and tool navigation, result count and empty state.
  Domain and manager prefix lookups wait for a 500 ms typing pause; Refresh or
  Enter searches immediately. Queries run in the background, cancel on new input,
  and discard stale results. Blank input clears results without querying.
- Qatch: call details and summaries, ANI exact/contains matching, optional
  exclusion of video-only records (`cd.CallId <> 99999`). Both date pickers expose
  time in Eastern time, and all four views preserve the selected start time.
- Qadence: UTC date/time bounds, exact case-insensitive domain/hostname filters,
  profit-center prefix, session details or distinct employee view.
- Resources: explicit Load (no per-keystroke queries), case-insensitive exact
  Domain ID by default, optional prefix matching and security-group prefix.
  The result is limited to 200 rows. `%` and `_` in prefix fields are literal.
- Logging: details or level-3 error-message counts, parameterized dates, domain,
  hostname, message contains, and comma-separated numeric application/subcomponent
  IDs. Optional custom SQL expressions remain an advanced trusted-user feature;
  they are not parsed or treated as ordinary text search.
- Qadence, Resources, and Logging run their bounded queries off the UI thread,
  display elapsed loading time, and offer Cancel. A canceled result is never
  applied to the grid. Closing an active page cancels its request first.

## Resource performance

The old Resource page queried on every edit and its Load button constructed an
incorrect domain condition. Explicit loading avoids overlapping repeated work;
the new exact mode avoids unnecessarily expanding a one-person lookup into a
prefix search. Parameterized filters fix quoting and resource-only lookup errors.
The grid resizes displayed columns once after loading rather than growing the form.

The live plan identified a more important bottleneck: filtering `lower(domainid)`
on the mapping table scanned approximately seven million rows. The app now applies
the equivalent case-insensitive filter to the joined employee table, then uses the
existing mapping-domain index for the equality join. A read-only representative
check on 2026-11-06 returned 93 rows in both plans: server execution changed from
3150 ms to 121 ms, and the optimized measured query round trip was 0.50 s. This is
one lookup, not a general performance guarantee. Initial connection setup measured
2.88–5.23 s separately; later pooled connections and different server/network loads
can differ.

Review the optional `Database/Resource-performance.sql` with the Automation DBA.
An employee lower-domain expression index could remove the remaining smaller
employee scan if justified. No indexes were changed for the measured improvement.
EmpUtils does not execute this script or change any database schema.

## Light and dark appearance

Use **Theme → Light / Dark** at the top right of any page. The change applies
immediately across open windows and to pages opened later, keeping loaded results,
filters, dates, and column widths intact. Dark uses charcoal surfaces and muted
status tints; Light uses pale surfaces with the original red/green/yellow meanings.
Native date/time editing behavior is retained.

The choice is saved immediately in `%LOCALAPPDATA%\EmpUtils\appearance.xml`,
independent of the executable/build folder, and restored on startup. No preference
or a damaged/unsupported file falls back to Dark. If saving is denied, the theme
still changes for the session and a warning explains why it could not be remembered.
This changes only EmpUtils; it does not change the Windows theme or query databases.

## Recording playback, optional downloads, and program-code SQL

Open **Recordings** from the home page. Select **CallDetail IDs** or **Audio
filenames**, paste 1–500 comma/newline-separated values, and click **Collect**.
By default this performs one parameterized Qatch lookup without downloading recordings.
A target program code is needed only to prepare SQL; a download folder is needed
only when downloading. The grid shows current
program codes, audio/video names and locations, local paths, and individual outcomes.
Unmatched inputs are shown explicitly and never enter the generated UPDATE.

For the supplied location format, `awsuse1prdstqatch01/CallRecordings/.../15/12`
and `US_...mp3` resolve to `s3://awsuse1prdstqatch01/CallRecordings/.../15/12/US_...mp3`.
`s3://bucket/prefix` and complete object paths are also supported; object key case,
Unicode, spaces, and literal percent signs are preserved. Non-S3 locations are
reported as skipped. Exact audio filename matching is case-sensitive.

- AWS CLI v2 must be installed on PATH (it is present on this development machine).
  Enter an AWS profile or leave blank for the normal credential chain. The profile
  dropdown reads configured profile names on demand. Existing SSO profiles require
  a valid CLI session (`aws sso login --profile <profile>`). Region defaults to
  `us-east-1`.
- **Temporary credentials…** accepts an access key, secret, and session token or
  an AWS environment-variable export from CyberArk/AWS. Secret/token fields are
  masked. Credentials stay in memory and are passed through the AWS CLI child
  process environment, never arguments, settings, or SQL. Clear credentials
  returns to profile/default-chain authentication. No share or AWS permissions are changed.
- Select a result and use **Play audio / Play video** to stream directly from S3.
  WAV, MP3, and MP4 use an in-app Windows media player and require compatible
  Windows codecs. VNC uses the built-in decoder with bounded HTTP range reads;
  its player includes Play/Pause/Stop and an 8/16-bit selector. The player includes
  a full-width, keyboard-focusable seek bar. Enter `mm:ss` or `hh:mm:ss` in
  **Time** and click **Go** (or press Enter) to jump. Native media seeks within its
  known duration. VNC reconstructs earlier frames in the background when seeking;
  this can transfer substantial data and take time for distant positions. Its
  seek bar covers the explored time range; **Go** can request a later time, and
  **Stop** cancels an outstanding VNC seek. Streaming creates
  no app-managed recording file, although player/network buffering still occurs.
  Private signed URLs stay in memory and expire after one hour or when temporary
  credentials expire, whichever occurs first. Click Play again to obtain a fresh URL.
  The current AWS identity needs S3 GetObject and, when applicable, KMS decrypt access.
- **Download selected** saves the selected recording. Enable **Download on collect**
  to download each distinct audio object after lookup; **Include video** also includes
  the associated VideoFile/VideoFileLocation when available. Downloads are sequential,
  cancellable, and never overwrite existing files; incomplete temporary files are
  removed. Successful downloads remain when the batch is canceled. The lookup is
  limited to 5,000 recording rows; broader results require narrower inputs.
- The read-only SQL preview prepares a transaction updating only distinct matched
  CallDetail IDs in `dbo.call_details`, with `RETURNING` and `COMMIT`. **Copy SQL**
  and **Save SQL…** export it for review and execution against the writable Qatch
  endpoint. **EmpUtils does not execute it.** Matched calls remain in the script even
  if downloads fail or are skipped; review the individual outcomes first. Changing
  the target code refreshes the preview; invalid input clears stale SQL.

## Call Analytics results

Logging also provides **Sort → Descending / Ascending** before its row limit.
Load logs orders by LogDateTime (newest/oldest first); Error summary orders by
ErrorCount (highest/lowest first). Descending is the default.

Hold **Ctrl while clicking Call details or Load logs** to fill Domain ID from the
clipboard and load with that value. Surrounding whitespace is trimmed. Empty,
multiline, overlength, or busy/unavailable clipboard content shows a status message
and does not start a query or replace the existing Domain ID. Normal clicks retain
typed-domain behavior; summary buttons do not use this shortcut. On Call details,
Ctrl-click applies the clipboard domain even alongside an exact CallDetail ID.
Clipboard Domain IDs are SQL parameters, including values containing apostrophes.

Call Analytics reports **Total calls loaded** in the status bar. Call Details
counts distinct non-null CallDetail IDs; summaries sum the loaded CallCount groups.
The total covers the returned rows within the selected row limit, not all database
matches. Row count and query elapsed time are also displayed. Department and
StateCode are the final two detail columns.

The status bar also separates video-only (CallId 99999), LiveVox (CallId 999),
ReQorder (remaining calls whose audio filename contains literal `_Audio_r`,
case-insensitively), and Other. Explicit CallIds take precedence over filenames;
each distinct call belongs to one category. Summary views include those count
columns per group and use EXISTS for the filename test so multiple recording rows
do not multiply call counts. Counts reflect the loaded groups/rows only.

**Sort** selects Descending (default) or Ascending before the query's row limit.
Details sort by CallDetail ID; By date sorts by date; By program sorts by call
count; By client sorts by date then count. Reset restores Descending. Clicking
column headers still sorts the already loaded grid.

In Call Details, both recording locations starting with `aws` (ignoring case and
surrounding whitespace) produce a light green row. AudioFileLocation not starting
with `aws`, including blank/NULL, produces light red. AWS audio with non-AWS/missing
video keeps the existing styling, including gray for short calls. Selection keeps
the storage tint visible; the five-second yellow copy feedback takes precedence.
Summaries without recording-location columns retain their normal styling.
Video-only calls ignore AudioFileLocation entirely: VideoFileLocation starting
with `aws` is green; other or blank video locations are red.

## Sandbox verification

Run `powershell -NoProfile -ExecutionPolicy Bypass -File .\verify-sandbox.ps1`.
The script uses the installed VS 2022 MSBuild and Windows SDK explicitly, with
separate project outputs/cache under `%TEMP%\EmpUtils-Sandbox`. It runs offline
checks, saves UI screenshots there, and prints the verified executable path.
It does not request elevation, change permissions, or access databases. Use
`-BuildRoot`, `-MSBuild`, or `-WindowsSdkPath` to choose other installed locations.

## Grid shortcuts and Agent info

- Double-click any nonempty data cell to copy its displayed value, including
  date/number formatting. This works across all forms and employee activity grids.
  Headers and blank cells leave the clipboard unchanged.
  A successful copy highlights the row yellow for five seconds, then restores its
  normal appearance. Copying another row moves the highlight; rebinding or sorting
  clears it safely. Logging rows with LogLevel 3 use a subtle red background.
- Columns can be resized manually. Logging no longer resets Message width during
  repaint, and employee activity grids size once when loaded. An Avaya/Qatch update
  during the same load preserves widths already adjusted by the user.
- Agent info uses the shared compact layout with Domain ID and department prefix
  filters, Days (1–90, default 7), Max rows (1–1000, default 200), and Load/Cancel.
  Both filters apply together. Typing does not query; Load or Enter starts a
  background query. Its date window uses the database server's GETDATE(), as before.

## Employee validation (configurable days plus today, Eastern)

After an employee lookup, select the employee row and click **Load details** in
the activity panel. This explicitly loads Qadence logins and Qatch daily call
counts plus Avaya daily counts in parallel; selecting rows alone never starts these extra queries.
Drag the horizontal divider above the activity panel to give more space to
employee results or activity. Its position is retained while switching employees
and changing Days in the current window; both panels have minimum heights.
The compact **Days** input defaults to **3** and accepts whole numbers from **1 to
90**, shared by both queries. Invalid values do not start queries. Changing Days
clears previous results; the input is disabled while loading.
The lower bound is midnight Eastern that many calendar dates before today, and the
upper bound is the current captured time (exclusive). For example, at November 6,
2026 14:00 EST with Days set to 3, the window is November 3 00:00 EST through November 6 14:00 EST.
Both queries use the same instants. The heading shows both boundaries in Eastern
time. This replaces the original rolling 72-hour window.

- Qadence uses the existing `Qadence` connection and `dbo.sessions` joined to
  `dbo.employee`. It reads session starts within the window, not sessions that
  began earlier and merely remained active. Query boundaries use UTC, but login
  and heartbeat timestamps are converted for display in Eastern time (EST/EDT,
  with DST handled automatically). Client IP and VDI IP are separate columns,
  decoded from the existing clip/vmip packed IPv4 values; hostnames remain separate.
  Only the newest 200 sessions are displayed, with a visible partial-results
  message if a 201st session exists.
- Qatch uses the existing `Qatch` connection and `dbo.call_details`. As confirmed
  for this dataset, CallDate is stored as Eastern wall-clock time, so its query
  boundaries use Eastern time via Windows `Eastern Standard Time` (including DST).
  Daily counts are grouped by Eastern date. Calls (all) includes video-only
  records; Video only uses CallId = 99999, and Calls excl. video uses the explicit
  CallId <> 99999 condition. The latter also excludes NULL CallIds, consistent with
  SQL comparison semantics, rather than being calculated as all minus video.
- The display includes the selected number of previous dates and today's partial
  day (four dates by default), except when the upper bound is exactly midnight. Dates with no calls
  are shown as zero only after a successful query.
  A database failure displays Unavailable, not a misleading zero count.
- Avaya calls use the Qatch database's `echi_r17_dbo.qorc_ftp_files` and
  `echi_r17_dbo.qorb_ftp_files`, mapped through `cms_reporting_r17_root.synonyms`
  using anslogin/value and acd/acd_no. The supplied query's filters are preserved:
  dispositions 1 or 2, duration minus disptime greater than zero, and agname
  synonyms matched to the selected Domain ID. `AgentsToIgnore` is omitted as requested.
  `segstart` is treated as Eastern time, with the same inclusive start and exclusive
  end as Qatch. Counts are grouped by segstart date after UNION deduplicates the
  supplied complete record projection. These are record counts, not distinct UCIDs;
  transfers/segments and source coverage can make them differ from Qatch counts.
  Each count source loads independently. A successful query with no matching rows
  shows zero; a failed or pending source stays blank. Hover over the status for
  the full source error. Only the selected employee's aggregate counts are requested.
- Eastern timestamps without offsets cannot distinguish the duplicated hour at
  the autumn DST transition. An exact event-level distinction during that hour
  requires an offset/UTC timestamp in the source data.
- Each source displays its own loading/error/cancel state. Changing employee or
  rebinding employee results clears the panel and cancels old requests. Late
  responses from a former employee cannot replace the current results.
- These are read-only queries. No employee, session, or call records are changed.
