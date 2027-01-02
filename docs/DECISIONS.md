# Engineering decisions

These decisions explain constraints that are easy to lose when changing the
code. [Architecture](ARCHITECTURE.md) describes current behavior. [Maintenance](MAINTENANCE.md#maintenance-queue)
tracks remaining risks. Each entry is active unless marked superseded.
When a choice changes, keep its ID, link its replacement and retain the reason.
Commit IDs below work with `git show` in a full clone.

## D01. Keep a separate Windows identity

StellaTide grew from Codex Usage Widget. A shared startup entry, mutex, pipe or
settings directory would let one installation disturb the other. Import missing
display preferences once and leave the old app's files and hooks intact.
The legacy pending-reset check prevents a second client from spending a credit
whose first request is unresolved. It has a separate lifetime from migration.

Keep both [MIT notices](../LICENSE). Review [upstream changes](MAINTENANCE.md#reviewing-upstream-changes)
individually because some were already backported. Reconsider each compatibility
path only after verifying the failure it prevents. History spans `203fdc5`,
`9abc0f1` and the internal rename in `4880c4d`.

## D02. Keep the Windows shell in one WPF application

Tray, taskbar placement, DPI and activation share one Windows lifetime.
[App.xaml.cs](../src/StellaTide/App.xaml.cs) assembles the services explicitly.
Keep business rules testable outside WPF and platform calls in Infrastructure.
The self-contained x64 package includes the runtime. Trimming stays off because
WPF relies on runtime binding and resource lookup.

Revisit a boundary when an actual change needs a different lifetime or an
independent test seam. Prefer a focused controller before adding another
project or framework. See [dependency direction](ARCHITECTURE.md#dependency-direction)
and [Windows packaging](RELEASING.md#windows-widget).

## D03. Separate data sources from built-in plugins

The shell needs its pinned quota even with every detail section disabled. Optional
sources should stop when their last consumer leaves. Typed feeds let several
sections share one worker and let a new reading type stay independent of Codex.
Keeping subscriptions alive while the panel is hidden avoids repeated startup.

Windows introduced this separation in `7267e7d`. Both desktops now need
the same switch identities, shared subscriptions and shutdown rules. Keep
them in [Core](../src/StellaTide.Core/Application/Plugins/) under [D14](#d14-share-rules-in-one-net-library).
Each host registers only the sections it implements and owns the native
controls and local preferences. Both hosts share the shell's quota feed
between Overview and Credits & Limits. Token Activity and Usage analysis
share one local scan per enabled source. On Mac, binding the details to the same
snapshot prevents an old account's data from being paired with a later
quota response.

Use a separate lifecycle in the same catalog for [session monitoring](#d16-keep-one-session-indicator-across-both-desktops).
It runs with the panel closed and owns long-lived connections and trusted
hooks. A default-on section bit would turn on monitoring for Mac users who
never selected it. Keep each platform's existing default and save an
explicit monitoring choice independently of the four home sections.

Keep the original three disable bits. Use the fourth bit as explicit consent
for analysis. That preserves every previous chart selection and prevents an
upgrade from silently starting detailed collection. Changing analysis alone
must preserve the chart's account data during a network outage.
On Windows the active selection belongs to the app, since rebuilding a
source from a locked preference file could silently restart analysis.
Let the user retry the latest selection without enabling any source.

The [temperature example](../tests/StellaTide.Core.Tests/DataFeedTests.cs)
exercises the same contract with a source unrelated to Codex. Revisit the
in-process catalog if an integration needs isolation or a separate installation.
See [the extension guide](ARCHITECTURE.md#extending-the-app).

## D04. Keep Codex sign-in with the CLI

The local app-server already owns account access. Use its supported requests
and let Codex manage hook trust. When trusted hooks miss events, recover only
the required task metadata locally. Treat logs as private. Match question IDs
in memory and request existing titles only when the user inspects a dot or
opens the session list. Never derive a title from a prompt or preview.

Review any expansion of data access separately. GitHub update credentials
have a different purpose and boundary under [D10](#d10-keep-updates-separate-from-codex).
See `6a9d746`, `ee4f2a0` and [the data inventory](USAGE.md#local-data-and-privacy).

External diagnostics and exception messages can include private paths or
payloads. Classify errors in memory and [test the resulting log](../tests/StellaTide.Tests/DiagnosticPrivacyTests.cs)
with synthetic markers in both process streams.

## D05. Choose one token source per day

Account history and local counts overlap. Adding them double counts work.
An account entry wins for its date, including an explicit zero. Only missing
dates use local counts. Keep lifetime statistics account-only. Local counts
cover the machine's Codex home and can span multiple accounts.
Reusing an account snapshot after a failed read is valid only for that same
account. A sign-in change invalidates both the snapshot and outstanding reads.

Mac checks quota and history using separate short-lived clients. Wait for
quota success before starting an account read. If the CLI omits the quota
account ID, a later success may represent another user. Read history afresh
in that case. When both replies carry IDs, reject a conflicting pair.
Two history reads can also identify a switch before the next quota refresh.
Pass in-memory fingerprints through even if a reply has no totals. Otherwise
old account zeroes could continue to hide local usage after a switch.

Revisit the merge rule if Codex distinguishes partial daily totals from final
ones. Preserve the [zero and missing-day cases](../tests/StellaTide.Core.Tests/TokenActivityMonitorTests.cs).
See `26f54ff` and `10465e2`.

Apply this rule inside one client. A local desktop source can supply a
28-day total, daily peak and active-day count without an account history.
Keep the [source and history policy](ARCHITECTURE.md#token-sources) together.
This allows a different reader to reuse the chart and analysis without
inheriting another client's account metrics.

Keep the cache numerator and denominator on the same local records. An
account daily bucket provides no reliable cache breakdown. Combining it
with a local numerator would mix scopes. Dividing summed cache reads by
summed input also avoids giving small requests disproportionate weight.
Price verifiable models at a documented standard-rate snapshot per record.
This handles long-context tiers and write premiums while keeping missing
prices visible in the coverage count. Subscription billing remains outside
the app.

## D06. Verify task outcomes and keep reminders until acknowledged

Hooks can arrive late or go missing. A stop can also mean an interruption.
Reconcile by thread and turn, then require a verified terminal outcome before
creating a reminder. A timeout proves neither success nor failure. Fixed
display timers would lose results while the panel is closed. A read receipt
or a newer turn retires the result.

Codex can omit attached chats from its list. Use the attachment's own identity
and read state. Revisit the fallback if the upstream list contract changes.
The side-chat fix (`f5c9d71`) merged as 1.0.1 and first shipped in `v1.1.0`.
Use `git tag --contains <commit>` to distinguish merged changes from tagged
versions. See `9e64d3f`, `6a9d746` and [session transitions](ARCHITECTURE.md#session-activity-and-unread-results).

## D07. Let Claudian own native read synchronization

**Retired behavior.** Bridge originally wrote Codex read state (`5adc684`)
and retried transient preflight checks (`4d77e7f`). Bridge 0.3.0 removed both
the writer and its switch (`b4f41e0`) after [Claudian added native read synchronization](https://github.com/YishenTu/claudian/pull/2417).
Two writers could race a new reply or a manual unread mark.

Bridge still supplies local outcome receipts, waits and titles on demand. A failed
turn can clear locally while remaining unread in Codex. A delayed sidebar
refresh alone is insufficient reason to add another writer. Recheck the
[adapter](https://github.com/XingHaiHuShen/StellaTide-Bridge/blob/main/tests/claudian.test.js) when Claudian changes
its capabilities. Verify actual visits independently of the connection badge.

Claudian's temporary Codex forks can be absent from a second app-server's
history even while tools are running. Use the live binding in Bridge for
these dots and withdraw them when the binding ends or expires. Inferring
a result from a hook Stop would risk a permanent unread reminder. A side
title may contain the opening prompt, so request only the verified parent's
name on demand and keep the side chat number visible.

## D08. Bound the cost of a resident widget

Account history changes less often than local activity. Query at plugin start,
local date change, manual refresh and confirmed account changes. Close the dedicated connection after each
query. This trades startup latency for fewer idle processes. Reuse validated
local counts, defer hidden chart rendering and cap continuous breathing at
24 fps. Quota and session checks keep their own schedules.

The Mac activity client can serve both startup trust checks. Keeping it for
the entire minute between trust checks would leave a child process running
even with no sessions. A short grace period lets it exit early, while actual
session queries retain the longer reuse period. On both hosts, keep enough
directory metadata in memory to notice a resumed old log. This costs memory
proportional to the number of files and avoids opening every historical log.

Windows can reuse a large, closed log across restarts without rereading it
in full. Equal timestamps and three matching samples can miss a same-size
edit. Query the [open file's revision](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-fsctl_read_file_usn_data)
and keep only a digest. If unavailable, give up the disk shortcut for that
log. Keep sharing writes with Codex even when Windows coalesces revisions.

On Mac, rebuild the log index in bounded passes after launch and reuse it
only in memory. This avoids persisting another copy of usage data and tying
the Mac app to the Windows cache format. Large histories can take longer
to fill after restart. Measure that cost before adding a persistent cache.

Keep the extra local detail and all Antigravity history in memory on both
hosts. Rebuild details on demand within the scan budgets. Preserve validated
chart checkpoints while rebuilding so enabling analysis does not temporarily
reduce a day's count. A second independent scanner would duplicate the most
expensive reads and race the first one on growing files.

Before increasing polling or animation frequency, compare the same visible
and hidden workloads, including child processes, using consistent memory metrics.
Daily counts and analysis share fork detection because a copied snapshot
can look like a valid increment in isolation. An older chart cache cannot
prove which counts came from the child. Rebuild it and store only whether
the checkpoint belongs to an inherited segment. Keeping the validated
chart during a detail rebuild avoids showing the file's first few batches
as the total. Taking the larger total would also hide genuine corrections.
On Windows, a bounded rotation checks completed files for equal-stamp
edits during a run. Keep scanning directory metadata even for old logs.
A writer can resume in an old directory without updating the write time.

Keep a short in-memory history of exact snapshot fingerprints. A delayed
replay must not rewind the daily baseline. A permanent high-water mark
would lose increments after a real counter reset. The Windows chart cache
therefore rebuilds pre-fix totals and uses bounded header and tail reads
to recover recent evidence without storing event identities.

For Antigravity, give observed growth priority within the two existing
recent slots. Keep rotating the other slots through older files. The
deduplication set can derive the date from its UTC timestamp and the
scan's time zone. Size it as entries arrive because a large previous
history can shrink to a single record after a scope change.

See `10465e2` and [cache assumptions](MAINTENANCE.md#rebuilding-local-counts).

## D09. Treat credit redemption as irreversible

Cached quota can remain visible after a failed read. It cannot authorize a
reset. Confirm the account again after the dialog and check for revocation
before writing to Codex. Older clients with a count alone can still support
manual use if they identify the account and supply a current general quota
window. A model-specific limit alone cannot establish the scope of a reset.

Codex can report [initial workspace routing](https://github.com/openai/codex/blob/rust-v0.180.0/codex-rs/app-server/README.md#L970)
on a new connection for the same account. Accept only that explicit reason
without invalidating confirmation. A null, absent or unfamiliar reason may
signal a real switch, even when the same account returns. On a short-lived
Mac connection, handle a switch within the existing read deadline. Starting
a new process for every notification can repeat the same handshake forever.
Back off interrupted automatic checks independently of submitted requests.

A weekly-only reply is normal. A malformed sibling window makes the whole
snapshot unsafe for redemption even when one limit is usable for display.
Keep that distinction in the shared parser. A warning preserves the useful
reading without weakening preflight or reporting a successful diagnostic.
An alias can identify the general group by itself. If multiple groups claim
that role, their order gives no reliable priority. Keep only verified
windows they agree on and block redemption even for identical copies.
Apply the same rule to a repeated duration within a general group.

Mac separates [display details](../src/StellaTide.Core/Domain/CreditDetails.cs)
from [verified candidates](../src/StellaTide.Core/Domain/ResetCreditSelection.cs).
Two cards may expire at the same instant. A date or row number cannot identify
one. Keep the confirmation bound to its account and selection, and use the
same connection for its fresh read and write. A new connection could pick
up a different login before the next quota response identifies the switch.
Windows borrows the verified connection once. Mac keeps a dedicated one
open only for the operation.

Both apps reserve an automatic attempt in the local journal before sending.
An interrupted write can consume a retry, but a restart cannot grant more
attempts. On Windows an older pending automatic key with no attempt count
proves at least one reservation. Count it once and preserve the original
retry eligibility because its submission time is unknown. A legacy manual
key alone does not consume an automatic attempt.
Each host protects its own device. A local lock cannot coordinate two
devices signed in to the same account, so advise enabling only one.

Keeping an active opt-in on disk could revive a revoked permission after a
failed save. Move it into memory before use and restore it only on clean exit.
After a crash, the user must opt in again for affected accounts.

A missing response may follow a successful reset. Retry the original key.
A confirmed reset also needs a short guard so restarting during overlapping
final minutes cannot trigger the next automatic credit. See `0a901b0`,
[the current rules](ARCHITECTURE.md#expiring-resets) and
[restart tests](../tests/StellaTide.Tests/RateLimitResetAttemptPersistenceTests.cs).

## D10. Keep updates separate from Codex

Shared IP limits can block anonymous GitHub checks. Optional personal checks
use the account's shared API quota. The current Windows user protects the saved
token through DPAPI. Only the project's latest-release request may carry it
on Windows. The [Mac app](#d13-ship-mac-releases-independently) needs
the project's release list to find stable Mac tags.
Downloads and redirects stay credential-free. A new channel must preserve
source identity, package verification and rollback.

In-app updates replace only the Windows package. GitHub asset digests replaced
extra checksum downloads (`ecfd304`). See `0a901b0`, `8d5ecee` and the
[Bridge distribution decision](#d11-distribute-bridge-independently).

Matching a tag to the project version alone can still produce a ZIP the
updater rejects. Check the tagged commit's main CI job and exercise the real
parser and installer on the built package before granting publication access.
Serialize only final Windows publication. A newer tag can finish its checks
first, so compare numeric versions against Latest and all published Windows
releases while holding the queue slot. Reject equal or older candidates
and incomplete evidence. Mac releases leave Latest to Windows.

GitHub's generated PR titles mix languages and describe implementation details.
Write [two short change lists](RELEASING.md#write-the-release-notes) per version
and check both with the updater before publication. Keeping both in the release
body lets readers switch languages offline. Older free-form descriptions stay
on GitHub and never appear in the new update card.

## D11. Distribute Bridge independently

The [previous release](https://github.com/XingHaiHuShen/StellaTide/releases/tag/v1.2.1)
offered two ZIPs (`b6aaf49`). The Windows updater expects the latest stable
release to use `vX.Y.Z` and contain `StellaTide-win-x64.zip`. Obsidian expects
a tag matching the plugin manifest exactly, such as `0.4.0`, with separate
`main.js` and `manifest.json` assets. Sharing a latest release would let a
plugin update break Windows update checks.

[Bridge 0.4.0](https://github.com/XingHaiHuShen/StellaTide-Bridge/releases/tag/0.4.0) starts a separate release history.
Keep the plugin source, tests and installation guide in its repository.
Publish only the Windows ZIP here and leave past releases intact.
The Windows app never installs a plugin into a vault. Users can update
manually or use Obsidian when the plugin is listed.

The plugin ID, installation directory, vault key, snapshot and title protocol
stay stable. Maintain [the Windows reader contract](ARCHITECTURE.md#bridge-protocol)
here and [check both peers](MAINTENANCE.md#obsidian-companion) when changing it.
Each project must build and test without checking out the other.

## D12. Validate the Mac shell independently

The first Apple silicon preview needs a native menu bar and local tests
on Windows. Use a separate .NET 10 executable with a small set of public
AppKit selectors and explicit arm64 signatures. This leaves ABI, object
lifetime and event delivery to us. Exercise them on hardware. Revisit
official .NET macOS bindings when a Mac build host is available or the
native surface grows beyond the menu and dialogs.

The first preview linked selected Windows files. [D14](#d14-share-rules-in-one-net-library)
replaces those source lists. Each quota read
starts a short-lived CLI. This trades startup time for a simple lifecycle
and avoids keeping a second client resident between reads. Measure the
cost on the target machine before changing that policy.

The SDK signs the executable before the packer adds Finder metadata and the
icon. In 0.1.0 the ZIP was intact but macOS rejected the app because it had
no signed resource manifest. Keep cross-platform tests and the standalone
diagnostic, but assemble and sign the completed bundle on Apple silicon.
Verify the extracted copy with Apple tools. An ad hoc signature protects
bundle integrity. Gatekeeper also evaluates developer identity and
notarization. See [the Mac checks](MAINTENANCE.md#apple-silicon-menu-bar-app).

## D13. Ship Mac releases independently

Keep both platforms on `main` so changes to shared code receive Windows
and Apple silicon checks on the same pull request. Limit publication input
to a verified build of the exact main-branch commit. A pull request build
can exercise installation but cannot supply a release artifact.

Version 2.0.0 marks support for multiple quota sources on both platforms
and the first stable Mac release. Subsequent versions can ship independently.
Use a [separate tag and workflow](RELEASING.md#mac-releases) for Mac. Publish
the exact tested ZIP as a stable release with Latest disabled. This keeps
the Windows `/releases/latest` contract intact and avoids a second Mac build.
Actions artifacts alone expire and require a GitHub sign-in.

The last preview, 0.6.2, connects existing installations to the stable Mac
channel starting at 2.0.0. Earlier updaters require both a 0.x tag and a
prerelease, so publishing a stable version alone would strand them. Keep the
0.6.2 asset available. The transition verifies the exact filename and ZIP
root for the target version. It preserves the existing bundle identifier,
preferences and keychain service. Users confirm each installation separately.

Default to anonymous checks. Personal checks use the same verification rules
as Windows on each release page. The ad hoc signed app has no provisioned
keychain access group. Use the current user's local file-based keychain with
its default access controls ([Apple TN3137](https://developer.apple.com/documentation/technotes/tn3137-on-mac-keychains)).
A new build can need fresh approval. Keep the legacy interaction switch
scoped to a serialized synchronous startup read and restore it before making
any request. Let the user authorize access during an explicit check.

Share the bilingual notes parser and verified download stream. Installation requires a separate click. Let the running
app keep the previous bundle until its replacement responds. A successful
launch request alone cannot detect a crash during startup. Limit in-place
exchange to the known bundle layout and a writable local installation.
Keep quarantine and [manual recovery](../src/StellaTide.Mac/README.md#if-an-update-fails)
for OS policy, unsupported locations and interrupted updates.

App Translocation can change the running path even after the ZIP and
signature checks pass. Compare the actual executable path and version,
then require another AppKit response before transferring reset permissions.
An ordinary second launch exits. An update candidate holds the same menu
lease but stays hidden until acceptance. Keep the last installer reply as
the commit point. Waiting for a further reply after starting services risks
rolling back an already active replacement. A normal quit during that
decision is deferred within the candidate's connection deadline. Force
quit and power loss still require [manual recovery](../src/StellaTide.Mac/README.md#if-an-update-fails).

[Sparkle](https://sparkle-project.org/documentation/) supports ad hoc
apps with dedicated EdDSA keys. It would add a framework, a separate
appcast and a release signing key lifecycle. The [2.11.0 installer](https://github.com/sparkle-project/Sparkle/blob/2.11.0/Autoupdate/AppInstaller.m#L838-L856)
retires the old version without waiting for our menu bar readiness check.
For the arm64 app, keep the exchange in the existing process with
no privileged helper. This relies on GitHub over HTTPS for the asset
digest. Neither the ad hoc seal nor the local handoff authenticates the
publisher. Reassess independent update signing and Sparkle before wider
distribution, privileged installs or a more complex bundle layout.

## D14. Share rules in one .NET library

Three executables needed the same Codex parser. Two different weekly
pace formulas could put a half point on opposite sides of a rounding
boundary. Use one `net10.0` library and run its tests on both platforms.
Keep the existing namespaces and resource base name. The library ships
inside the product executables and has no separate release.

Select the CLI, choose storage and start background work in the host.
The 28-day merge, incremental parser and presentation rules are portable.
Each host validates its own files and chooses how long to keep the index.
The three Mac-only probe
files still compile in both Mac hosts. Keep version checks anchored to
the host that is being updated, regardless of where shared code lives.

## D15. Give Windows diagnostics an independent startup path

The portable installer accepts exactly three known files. An extra
diagnostic executable would require a package transition for existing
updaters, including those that skip versions. An Explorer ZIP launch
can also extract just one file. Dispatch `--diagnose` before normal startup
and reuse the installed executable. The window can outlive the widget, so
coordinate replacement with a named handle instead of waiting indefinitely
or terminating a diagnostic session. No new background service is needed.

Keep the Mac check independently runnable. It can distinguish CLI issues
from a broken application bundle. A damaged Windows executable still
requires a fresh copy. Revisit a separate rescue package if failures before
the Windows entry point become frequent.

## D16. Keep one session indicator across both desktops

The dot pattern identifies StellaTide even before the user opens a panel.
Keep ordering, coordinates, colors, thresholds and animation timing in
[Core](../src/StellaTide.Core/Views/Controls/TaskbarActivityLayout.cs).
WPF and AppKit own drawing, native accessibility and their idle icons.
The same monitor reconciles turns and receipts, so fixes for missed log
events and side chats apply to both hosts.

The session listener outlives the panel. Its preference, trust checks, waits
and read receipts must stay independent of home module visibility. Keep
the original settings entry and the session list shortcut. The module list
only needs controls for home sections.
Turning off the listener preserves reviewed commands and unread outcomes.
Removing commands remains a separate previewed change. A delayed
Stop may belong to an earlier turn. Keep the existing reminder until a
lookup establishes the order. A locked reminder file can delay that same
decision, so merge on recovery instead of saving over an unread snapshot.

Mac hooks invoke the installed app in a short-lived mode. A private Unix
socket avoids a shell dependency, a second binary and persistent event
queues. A closed app can miss a transient approval request. Use trusted
log recovery for lifecycle events and retain only pending results across
launches. The Mac host starts the listener and reader together after all
five hooks are trusted. Windows preserves its existing four-hook upgrade
path. Activity uses frequent reads while a session runs, so its Mac client
can stay warm. Keep the independent quota lifecycle in [D12](#d12-validate-the-mac-shell-independently).

Codex keys hook preferences by file, event and group and handler indices.
Moving an entry can transfer a disabled setting to another command. Update
managed commands in place. Leave an empty group when removing it would shift
later groups. On Windows, keep the slot before a third-party command when
consolidating copies. If that still moves another command, reject the edit.
[Mac](../tests/StellaTide.Mac.Tests/MacActivityHooksTests.cs) and
[Windows](../tests/StellaTide.Tests/CodexHookConfigurationManagerTests.cs)
tests cover these cases and changes between review and confirmation.

## D17. Share display choices and defer system preferences to each host

Use [General](ARCHITECTURE.md#general-settings) on both desktops. Only
an explicit selection changes the preferred quota window. A temporary
weekly-only response may reflect an account switch, so reevaluate the
original choice on every reading. Keep Windows layout and accent controls
and the Mac icon-only choice with their native hosts. Match the weekly
choice by exactly seven days. A lower bound alone would also label a
30-day window as weekly while the pace calculation rejects it.

Language and local time can follow different system preferences. Reuse
the same English and Simplified Chinese sources and format cached values
again on changes. Embed the Chinese resource in the Mac single-file app
so it remains available when satellite resolution fails. Check both
languages on the extracted, signed app.

Windows keeps its current-user startup entry. On Mac, use the system's
main app login service. Reading its status after a change or a return from
System Settings respects approval and revocation. A local on/off flag
could misreport either and trigger unwanted registration on restart.

## D18. Enable quota sources separately from display modules

An enabled client has its own permissions, credentials managed by its CLI
and background lifetime. A detail tab is temporary. Treating a tab switch
as a client change would interrupt Codex reminders and automatic resets.
A default-on plugin bit would silently opt existing users into a new CLI.
Use [explicit source choices](ARCHITECTURE.md#data-sources) on both hosts,
and save the pinned client and window in one operation. Read each platform's
old Codex window until the user makes a new choice.

Disabling Codex requires confirmation. Stop new redemptions before saving
the change and revoke all automatic grants, including inactive accounts.
Retain the existing request journal so uncertainty about a previous write
survives an off/on cycle. No other source can supply an account, offer a
credit or resume the schedule.

Use Google's local [usage command](https://antigravity.google/docs/cli/commands/usage/)
only for Antigravity quota. A shared allowance is one model group. Splitting
it into provider-specific percentages would double count the same pool.
The desktop app's [documented transcript location](https://antigravity.google/docs/hooks/#common-input-fields)
gives us local model records with timestamps. Keep their parser separate from
the CLI and exclude the IDE, command-line logs and private databases. A log
entry cannot establish live session state. The row format can change and
there is no stable global request ID. Matching copied records across files
avoids recharging inherited history at the cost of possibly merging identical
independent observations. Keep different timestamps even when a step number
repeats, flag uncertainty and describe coverage in records. Revisit these
rules if the desktop app exposes a versioned usage interface.

The Windows 1.6.4 executable lacks product metadata and the Mac signing
identifier is the generic `cli`. A publisher alone cannot identify this
tool. Use a reviewed executable digest per platform and verify the Google
signing requirement on Mac. This costs one sequential read per query and
requires [reviewing each new build](MAINTENANCE.md#antigravity-quota).
StellaTide never installs the CLI or searches inside unrelated app bundles.
