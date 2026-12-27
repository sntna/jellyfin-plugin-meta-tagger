# Jellyfin Meta Tagger plugin

## Scope

`Jellyfin.Plugin.MetaTagger` is a Jellyfin server plugin for Jellyfin
`12.0.0`. It reads metadata from Jellyfin `BaseItem` objects through server
services and adds generated tags such as `meta:genre:kids` and
`meta:rating:tv-y`.

Tag format is controlled by generated prefix, manual prefix, and separator
settings. Defaults are generated prefix `meta`, manual prefix `manual`, and
separator `:`, enter `meta` without the separator in Generated tag prefix.

Prefix and separator values are trimmed, and a prefix loses a trailing
separator. Saving from the dashboard rejects empty values, whitespace or
control characters, excessive length, and equal generated/manual namespaces:
nothing is saved, and the dashboard names the fields to fix. Settings saved
another way, such as a hand-edited file, fall back to safe effective defaults
for those values. The dashboard's tag examples follow the draft as typed.

The plugin does not generate interpreted policy tags such as `audience:kids`,
`tone:intense`, or `risk:high`.

## Quick start

1. Fresh installations use automatic Apply and post-scan runs. On the **Settings**
   tab, open **Automation** and select **Preview scheduled and post-scan runs** if
   you want read-only automatic runs.
2. Open **Sources & item types** and choose the Jellyfin details and item types
   you want to tag.
3. Select **Save settings** in the bar at the bottom of the page.
4. Optionally select **Check changes first** on **Activity** to preview configured
   item types across all libraries without changing tags.
5. Select **Apply tags now** for that scope, or select one item on **Items**
   and use **Apply tags now to this item**. No preview or confirmation is required.
   Apply recalculates current metadata and saved settings. **Stop item run** also cancels
   queued item work. **Save & apply tags now** saves the submitted draft before
   library-wide Apply; failed saves prevent generation.

**Activity** shows the scope and **Rules in effect**, the **Latest run**, and
**Proposed tag changes** from the latest generation preview. Proposed changes use
retained run details when a later Apply or cleanup replaced the latest-summary
preview, and identify outdated settings and incomplete or unavailable details.
**Items** browses and inspects items; its **Filter** dropdown filters preview
status on the loaded page. **Earlier activity** on Activity lists recent runs
and their available details. Recorded results never authorize applying tags.

Earlier activity keeps 20 runs, with up to 1,000 item details and 5 MiB of detail
data per run. Open a run's **Run details** to see its recorded rules, selected item
types, trigger, times, authorization, and processing coverage. Authorization
records permission; checked, updated, and remaining counts show the work done.
Item results distinguish Preview proposals, confirmed tag writes, unconfirmed
attempts, and ownership records that could not be saved. They retain added,
removed, and kept tags plus source explanations. Later settings or metadata edits
do not recalculate these results. Older, unavailable, or truncated details carry
an explicit notice. Earlier activity is read-only and never authorizes generation
or tag removal. Inspect the current item before retrying an unconfirmed update.

**Settings** groups configuration into cards. The **Try unsaved settings** aside
uses the current draft while Settings is visible, without saving settings or
changing tags. It sits beside the cards on wide screens and below them on narrow
screens. Leaving Settings stops searches and calculations while retaining the
query and selected item. Returning uses the latest draft. See the
[dashboard guide](dashboard.md) for scope, authorization, and Earlier activity limits.

## Settings guide

Genres, parental rating, and audio languages are shown first and enabled by
default. The other six sources start off inside the collapsed **Optional sources**
section. The **Sources & item types** card summary names every enabled choice even
while that section is closed. Existing saved selections are preserved.

New installations select movies and series, use **New or changed items** with
automatic Apply and post-scan runs, and keep outdated tags. Episodes, generic
videos, and parent-series inheritance start off. Existing items are excluded
from automatic generation until explicitly authorized through Apply.
Each card summarizes its draft values, and **Edit** opens it. The item-type
summary says whether episodes include series metadata. Validation opens the
cards and hidden editors that hold invalid values so they can be corrected.
**Edit rules ›** on Activity opens Settings. Saved settings stay visible on
Activity; a draft does not change them.

Settings are saved only with **Save settings** or **Save & apply tags now** in the
sticky bar that appears while changes are unsaved. **Discard** restores the saved
settings. Runs always use saved settings.

For library tagging, Jellyfin's **Apply metadata tag changes** scheduled task
uses current saved settings and metadata across all libraries, with selected
item types, protections, and run limits. The Automation card links to Scheduled
Tasks; the link does not save or launch anything. Save the draft first. Choosing
automatic Preview does not prevent this explicit Apply task from writing tags.
Turning off post-scan runs does not remove any independently configured
Scheduled Tasks triggers.

**Maintenance** holds next-run actions, tags from an earlier installation, and
**Remove plugin tags**. The Items inspector's **Preview tag removal** action opens
Maintenance and selects that item. Leaving Maintenance clears its confirmation;
a fresh removal preview is required before confirming again. Run limits, log
privacy, and outdated-tag choices are in Settings.

### Tag format

- **Generated tag prefix** is the first part of a generated tag. Enter
  `meta` without the separator.
- **Separator between tag parts** joins the prefix, source, and value. The
  default `:` produces `meta:genre:animation`.
- **Manual tag prefix** and the separator identify tags to keep and exclude
  from keyword sources. Enter `manual` without the separator. Manual control tags use this prefix too.

The generated and manual prefixes must be different. Prefixes cannot contain
spaces or control characters.

Manual control tags use the chosen manual prefix and separator. With the
defaults, add one of these tags to an item by hand:

- `manual:tagger:skip` skips the item. The plugin does not change its tags or
  plugin tag record.
- `manual:tagger:lock` is an older name for `manual:tagger:skip`. It remains
  supported for existing libraries but is not a Jellyfin metadata lock.
- `manual:tagger:force` checks the item during a scan of new or changed items even when it
  looks unchanged. Remove this tag when the extra check is no longer needed.

Use Jellyfin's **Lock this item to prevent future changes** option for a full
metadata lock, or lock the **Tags** metadata field when only tags need
protection. The plugin skips an item protected by either lock without changing its tags or plugin tag records.

### Metadata sources

The default sources are **Genres**, **Parental rating**, and **Audio languages**.
Studios, production countries, production year, subtitle languages, existing
tags as keywords, and metadata providers are optional and start off.

- **Genres**, **Parental rating**, **Studios**, **Production countries**, and
  **Production year** copy those Jellyfin values into normalized tags.
- **Parental rating** uses Jellyfin's **Custom rating** when it is set and
  otherwise uses **Parental rating** (`OfficialRating` in the server API).
- **Audio languages** copies recorded audio track codes, including commentary.
  **Subtitle languages** copies recorded subtitle track codes, including forced
  subtitles. For example, `eng` becomes `meta:audio-language:eng`.
  Blank and undetermined (`und`) codes are skipped. The plugin does not infer
  the original language or use Jellyfin's metadata language preference.
- **Metadata providers** creates a tag for each provider with an ID, such as
  `meta:provider:tmdb`. It does not copy the provider ID itself.
- **Existing tags as keywords** copies existing source tags into
  `meta:keyword:*` tags. Tags already recorded by the plugin and tags with the generated or manual prefix and separator are excluded.
- **Maximum keyword tags per item** limits how many existing tags are copied. `0`
  means no limit.
- **Skip existing tags that start with** ignores keyword sources that begin with any listed
  prefix. Separate entries with commas or semicolons.

### Item types

Movies and series start selected; episodes and generic videos start off.
**Include series metadata in episode tags** also starts off. When enabled, it
adds the parent series' metadata alongside the episode's own metadata. Track
languages always come from the item itself.

### Automation

Fresh installations default to **New or changed items**, automatic Apply, and
post-scan runs on. Saved modes are preserved on upgrades. The minimum interval
between post-scan runs is 30 minutes.

- **Items to check per run** offers **New or changed items** to skip items whose
  metadata, tags, and settings match the plugin records, or **All selected item
  types** to recheck them. Both respect Jellyfin locks, skip tags, and run limits.
  Preview, Apply, Generate metadata tags, and runs after library scans use this
  choice. A next-run action can override it for the daily Generate metadata tags
  task.
- **Preview scheduled and post-scan runs** keeps tags unchanged during Generate metadata tags,
  Check all items for metadata tag changes, and runs after library scans. Clear
  the checkbox to let these runs apply changes. Preview metadata tag changes
  always previews; Apply metadata tag changes always applies allowed changes.
- **Run after a library scan** starts the configured default
  run after a scan. **Minimum time between post-scan runs** skips a run if the previous post-scan
  run was too recent.

### Outdated tags

Outdated tags are plugin tags that the current metadata and settings no longer
generate. A genre tag can become outdated when you edit the genre in Jellyfin.
**Keep** is the default; removing outdated tags requires an explicit selection.

- **Keep** leaves these tags alone.
- **Keep and show in results** also lists them under **Outdated tags to keep**.
  They contribute to **Items with tag differences**, but Apply keeps them.
- **Remove when applying changes** lists them under **Tags to remove** and
  allows their removal during Apply. Preview never changes tags.

**Include tags from an earlier installation** on the Maintenance tab records tags
with the current generated prefix and separator that the plugin has no records
for, including outdated and hand-entered matching tags. They can then be removed
according to the Outdated tags setting. **Next scheduled run** records them on
daily and post-scan runs until the daily task completes its cycle, even if some
items fail. It stays on while existing items with unrecorded tags wait for
**Apply tags now**. Protected items do not keep it on. After an upgrade from
0.2.0 partway through a cycle, run history may not show whether some tags still
wait. It then clears, and the run result says to run **Apply tags now** first.
**Every library run** records them on all library tagging runs.
Tags that match the current generated output can become plugin tags without
this option.

### Remove plugin tags

Plugin tags are recorded for an item after the plugin adds them or recognizes
existing matching tags. A matching prefix alone does not allow removal.

Choose all libraries or find one item, then select **Preview tag removal**.
It lists tags that can be removed without changing tags. Review the list,
select the confirmation checkbox, then select **Remove listed tags**.
Changed settings require saving and a new preview before removal.

This action creates no replacement tags. It works while Meta Tagger is off
and includes previously tracked item types that are no longer selected. It keeps
tags with the manual prefix and separator and tags absent from the plugin's records. Jellyfin
locks and skip tags also prevent removal.

To prevent tags from returning, clear **Turn on Meta Tagger** and save before
removing tags. For one item, remove its plugin tags, add the configured manual
skip tag in Jellyfin, then turn tagging back on and save. The default skip tag is
`manual:tagger:skip`. Remove any existing lock or skip tag before tag removal.

Run limits also apply to removal. If a run stops at a limit, select **Preview
tag removal** again and confirm the remaining removals.

Editing settings, changing the selected item, or leaving Maintenance clears the
affected removal preview and confirmation. Leaving the dashboard ends the
preview session; requests already sent to Jellyfin can still finish. Edits made
while saving remain unsaved until you save again.

### Limits and privacy

**Maximum items checked per run**, **Maximum items updated per run**, and
**Maximum minutes per run** stop a run at the chosen limit. `0` means no limit.
One item update can change several tags. **Pause after each item update** reduces
server load. **Hide item names and tag values in routine logs** uses item IDs
and counts instead.

### Maintenance

Use **Save settings** to queue **Next-run actions** for the daily Generate
metadata tags task. Post-scan runs keep using the saved default mode.
These actions do not affect **Apply tags now**,
**Check changes first**, or the separate Preview metadata tag changes, Apply
metadata tag changes, Check all items for metadata tag changes, or Rebuild plugin
tag records tasks.

The daily task clears the action it used when it finishes the cycle, even if
some items failed. The run summary still reports those failures. The action
stays on if items remain, the task hits a run limit, or a problem forces it
to fall back to preview.

- **Recheck all selected item types** also checks unchanged items.
- **Rebuild plugin tag records** updates the records used to identify removable
  tags and skip unchanged items. It does not change tags in Jellyfin. It keeps
  records of tags the plugin still generates even when the item no longer has
  them, so it is safe to run on items whose tags were removed outside the plugin.
  It drops records of tags that are both absent from the item and no longer
  generated by the current metadata and settings.

**Include tags from an earlier installation** is described under
[Outdated tags](#outdated-tags).

## Tag preservation

The plugin keeps manual tags and tags it has not recorded for the item. It can
remove recorded tags even after the generated prefix changes. It keeps other
tags with an old prefix. Include tags from an earlier installation can record
matching tags only under the current generated prefix and separator.

Proven fresh installations set `PreviewOnly` to `false` and enable post-scan runs. Saved Preview or Apply choices remain unchanged, including settings saved after a fresh install. Missing configuration with prior installation evidence stays conservative; it does not prove a fresh install. Generate metadata tags, Check all items for
metadata tag changes, and runs after library scans honor it. In previews, item
tags remain unchanged, but plugin records and run history may be updated.

All five visible scheduled tasks are grouped under **Meta Tagger**. Their keys and
saved triggers are unchanged. Generate metadata tags defaults to once per day
and follows the saved automatic mode. Post-scan processing is a separate hook.
Both require tagging to be enabled and selected item types. Neither authorizes
backfill. The persisted baseline excludes existing items until explicit Apply
authorizes them. Eligible later additions can receive tags automatically. An
existing item whose plugin tag records hold a confirmed write by the plugin is
already managed, so automatic runs keep maintaining it without new authorization.
Incremental processing can enumerate the full selected scope and skip unchanged items.

Explicit Apply grants backfill after the library baseline is verified, including
when the verified baseline is empty. Single-item Apply grants permission for its
revalidated target. Library Apply grants permission for the selected item types
across all libraries. If a run limit stops the first baseline capture, retry
explicit Apply to authorize backfill. A later automatic run can finish capturing
the baseline and will withhold baseline items that still need permission.
Permission persists if a later run limit stops processing after the grant.

### Unconfirmed installations

When the saved plugin settings are missing but evidence of an earlier installation
remains, such as saved task triggers or a tracking ledger, the plugin cannot tell a
new install from an existing library. It records the installation as unconfirmed,
previews only, and writes no tags. Every item reports its generation eligibility as
unavailable. This also happens when the very first settings write is interrupted.

Restore the saved plugin settings from a backup to recover the earlier policy. With
no backup, the dashboard offers **Confirm existing library**. Confirming records the
installation as established and authorizes nothing by itself: the baseline still
excludes every existing item until an explicit Apply authorizes it, and eligible
later additions can receive tags automatically. Confirming cannot recover the
automatic mode, selected sources, or item types that an earlier installation used;
review Settings afterwards.

`MinimumMinutesBetweenAutoRuns` skips post-scan processing when the latest tagging
run was too recent. Earlier activity records **Skipped: cooldown**, with no items checked
or tags written. The skip neither extends the cooldown nor queues a run. The next
library scan after the cooldown can run. The daily task does not use this cooldown.

### Jellyfin metadata refreshes

Jellyfin owns an item's tags, so a Jellyfin metadata refresh can remove tags this
plugin wrote. The plugin cannot prevent that. In Jellyfin 12.0:

- **Scan for new and updated files**, including the scheduled library scan, and
  **Search for missing metadata** keep an item's existing tags.
- **Replace all metadata** keeps only the tags a metadata provider supplies during
  that refresh, so tags this plugin wrote are removed. Starting it on a library or
  folder applies the same refresh to every item underneath it, which can clear
  plugin tags across a whole library in one action.
- **Identify**, which rematches an item to different metadata, removes an item's
  tags the same way.
- Saving an item in Jellyfin's metadata editor replaces its tags with the ones the
  editor submitted. This is separate from a refresh.

This describes Jellyfin 12.0, the server version this plugin targets. Later
Jellyfin releases were not compared.

The next plugin run restores tags for items it already manages. When the plugin's
tag records hold a confirmed write for the item, a run that applies changes
recalculates its tags from current metadata and writes them again, including for
an item in the persisted baseline. Previews report the difference without changing
tags, and **Check changes first** for a single item lists recorded tags that are
missing from it. Neither a check nor **Rebuild plugin tag records** forfeits the
restoration. An existing item the plugin has never tagged has no recorded tags to
restore and still needs an explicit Apply before the plugin tags it.

Locking the **Tags** metadata field keeps Jellyfin 12.0 from replacing an item's
tags, including under Replace all metadata. It also stops metadata providers from
supplying tags, and this plugin skips an item with that lock, reporting it as
**Protected** and leaving its tags and plugin tag records unchanged. **Lock this
item to prevent future changes** protects the item's tags by stopping its metadata
refreshes altogether, and the plugin skips that item as well. Use either lock when
Jellyfin and the plugin should both leave the item's tags alone; leave it unlocked
when the plugin should keep the item's tags up to date.

## Resource controls

- `MaxItemsPerRun`, `MaxWritesPerRun`, and `MaxRunMinutes` stop long runs before
  they can monopolize the server.
- `WriteDelayMilliseconds` adds a delay after each Jellyfin tag write.
- `MaxKeywordTagsPerItem` and `ExcludedKeywordPrefixes` limit how many existing
  tags are copied into keyword tags.
- `QuietLogging` omits item names and previewed tag names from routine item
  change logs.
- Preview runs show an item-by-item change list on the plugin dashboard and
  write `last-preview-changes.json` in the plugin data folder. The dashboard
  distinguishes loading, empty, outdated, incomplete, unavailable, and ready
  generation results. A later Apply or cleanup can use the retained generation
  history fallback; the export itself is unchanged.
- `last-run-summary.json` stores the last saved summary, including counts,
  run limits, estimated updates, and the preview export location. Run history
  also includes attempts that failed or stopped before saving that file.
- The plugin appends confirmed ownership updates and their run positions to
  `meta-tagger-state.json`, then folds them into a snapshot at the run boundary.
  It can recover from `meta-tagger-state.json.bak` if the primary file cannot be
  read.
- Completed full scans and record rebuilds remove records for items no longer
  returned by Jellyfin. Runs stopped by a limit keep those records.

## Downgrade to Meta Tagger v0.2.0

1. Stop Jellyfin and any other instance that uses the same plugin data.
2. Back up the Meta Tagger data directory, its matching saved
   `Jellyfin.Plugin.MetaTagger.xml` configuration, and the Jellyfin library
   database together. Keep `meta-tagger-baseline.json` beside the tag records.
3. From the source checkout for the installed journal-capable build, run the
   export with the .NET SDK pinned in `global.json`. Pass the plugin **data**
   directory that contains `meta-tagger-state.json`. This is typically
   `plugins/Jellyfin.Plugin.MetaTagger` under Jellyfin's configuration mount.

   ```sh
   dotnet run -c Release --file scripts/export-legacy-state.cs -- "/path/to/plugin-data"
   ```

4. Wait for the command to report that both schema-v1 files were exported.
   If the command is interrupted, keep Jellyfin stopped and rerun it. If it
   reports recovery from the backup, the export reflects that backup's
   records and progress.
5. Install Meta Tagger v0.2.0 while Jellyfin is stopped. Keep the exported
   `meta-tagger-state.json` and `meta-tagger-state.json.bak`, the matching XML
   configuration, and the library baseline in place. Start Jellyfin and use
   the same run settings to resume pending items.

The export folds the latest readable checkpoints into two matching JSON
files in place. Keep the data backup until you have verified progress in
v0.2.0.

## Data handling and logs

Meta Tagger reads the selected Jellyfin item's ID, name, path, type, tags,
genres, custom or official parental rating, studios, production countries,
provider names and IDs, production year, locks, recorded audio and subtitle
languages, and optional parent-series metadata. Provider IDs help detect
metadata changes, but generated provider tags contain the provider name only.

The plugin writes only the item's Jellyfin Tags field. It also stores its XML
configuration and files for tag ownership, previews, summaries, run
history, and the existing-library baseline in Jellyfin's plugin data
directories. Those records can contain item IDs, names, paths, and tag
values. Treat the Jellyfin configuration and backup directories as private data.

The baseline file holds one ID per item that was in the library when the
baseline was captured, so it grows with the library. The saved settings record
only that baseline's item count and a checksum of it. Generation withholds tag
writes when it cannot verify the saved baseline. Explicit Apply reports
**Baseline unavailable** in Activity with zero tag writes and zero new grants.
Stop Jellyfin and restore the matching Meta Tagger configuration and plugin data
directory from the same backup. Restart Jellyfin before retrying Apply.

Routine logs always include operational counts and may include item IDs. When
**Hide item names and tag values in routine logs** is off, logs can also contain
item names and previewed tag values. Exceptions raised by Jellyfin or another
component may contain more context than the plugin's routine messages. Review
and redact logs before sharing them.

Uninstalling the plugin never edits media tags. Run the confirmed removal
workflow before uninstalling if you want recorded plugin tags removed. Settings
and plugin data persist across restart, disable, enable, and upgrade. Retention
after uninstall depends on Jellyfin and is not part of the plugin's contract. A
reinstall with retained configuration preserves its saved mode and triggers. Only a proven fresh setup without prior configuration or installation evidence receives automatic defaults.

## Support boundaries

The dashboard supports Jellyfin's built-in Light and Dark themes and responsive
layouts. Third-party themes and server Custom CSS are best-effort only; report a
problem after reproducing it with a built-in theme. Unsupported Jellyfin server
versions, modified server builds, and manual packages that do not match a
published checksum fall outside the support boundary.
