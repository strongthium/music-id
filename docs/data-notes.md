<p align="center">
  <a href="https://strongthium.com" title="Strongthium Labs"><img src="https://raw.githubusercontent.com/strongthium/.github/main/profile/banner-2200x440.png" alt="Strongthium Labs: Take back control of your internet."></a>
</p>

[music-id](../README.md) › [Manual](README.md) › Data notes

# Data notes

What the MusicBrainz and AcoustID data sets look like, as checked on 2026-12-06 against the MusicBrainz export
`20261205-002220` and the AcoustID files of 2026-12-03. Code that reads them follows this page. Example records here use
made-up values.

## MusicBrainz

### Where

`https://data.metabrainz.org/pub/musicbrainz/data/fullexport/`

- `LATEST` is a small text file holding the newest folder's name, such as `20261205-002220`. There is also an empty
  marker file `latest-is-<name>`. Only the last two exports are kept.
- A new export appears twice a week, early on Wednesday and Saturday (UTC).
- Each folder has `SHA256SUMS` and `MD5SUMS`, one line per file in the form `<hex> *<file>`, plus a `.asc` PGP
  signature for every file. music-id checks `SHA256SUMS`.
- The server accepts `Range` requests, so downloads can resume.

### Files used

| File | Size (20261205) | License (from the `COPYING` inside it) |
|---|---|---|
| `mbdump.tar.bz2` | 7,813,886,183 bytes | CC0 1.0 |
| `mbdump-derived.tar.bz2` | 534,860,272 bytes | CC BY-NC-SA 3.0 US |
| `mbdump-cover-art-archive.tar.bz2` | 173,155,189 bytes | CC BY-NC-SA 3.0 US |

Not used: `mbdump-edit` (16 GB), `mbdump-editor`, `mbdump-stats`, `mbdump-cdstubs`, `mbdump-event-art-archive`,
`mbdump-documentation`, `mbdump-wikidocs`.

The cover-art dump is **CC BY-NC-SA 3.0 US**, like tags: MusicBrainz's download page and the export script both put it
under that license, and its `COPYING` says so. So "this release has a front cover" is NC-SA data, the same as genres,
and answers name it in `licenses.cover`.

music-id reads three of its tables: `art_type` (to find the type named `Front`), `cover_art` (each image's id, a
number past 32 bits, and its release) and `cover_art_type` (each image's types). A release has a front cover when one
of its images is of type Front; its release group has one when any of its releases has. `image_type` and
`release_group_cover_art` aren't needed: the Archive's own release-group address picks the group's image. In the
20261205 export: 7,765,365 images; 3,986,131 of 5,986,825 releases (67%) have a front cover, and 477,523 more (8%)
can show their release group's.

### Archive layout

- bzip2-compressed tar in the old GNU format (header magic `ustar  \0`). Names are short (under 100 bytes), but sizes
  over 8 GB would use GNU's base-256 size field, so the reader handles it.
- Every archive starts with the same five small files, then its tables in alphabetical order under `mbdump/`:

  | Entry | Example |
  |---|---|
  | `TIMESTAMP` | `2026-12-05 00:22:21.855108+00` |
  | `COPYING` | the license text |
  | `README` | a short note |
  | `REPLICATION_SEQUENCE` | `191009` |
  | `SCHEMA_SEQUENCE` | `31` |

- Cover-art tables keep their schema in the name: `mbdump/cover_art_archive.cover_art`.
- Tables come in alphabetical order, so one pass over the stream reads them in a known order, and the reader can stop
  once it has passed the last table it needs.
- music-id checks `SCHEMA_SEQUENCE` and refuses an export whose schema it doesn't know, rather than misreading columns.

### Table format

PostgreSQL `COPY` text: one row per line, columns separated by a tab, `\N` for null, and backslash escapes (`\\`, `\t`,
`\n`, `\r`, and octal forms) inside values. Columns are in the order of the `CREATE TABLE` statement in
`admin/sql/CreateTables.sql` of the MusicBrainz server, schema 31.

### Tables and columns

Core dump (`mbdump.tar.bz2`, CC0). Columns music-id reads are in **bold**.

| Table | Columns |
|---|---|
| `area` | **id**, gid, **name**, type, edits_pending, last_updated, begin/end date (6), ended, comment |
| `iso_3166_1` | **area**, **code** |
| `artist` | **id**, **gid**, **name**, **sort_name**, begin/end date (6), type, area, gender, comment, edits_pending, last_updated, ended, begin_area, end_area |
| `artist_credit` | **id**, **name**, artist_count, ref_count, created, edits_pending, gid |
| `artist_credit_name` | **artist_credit**, **position**, **artist**, **name**, **join_phrase** |
| `recording` | **id**, **gid**, **name**, **artist_credit**, **length**, comment, edits_pending, last_updated, video |
| `recording_gid_redirect` | **gid**, **new_id**, created |
| `release` | **id**, **gid**, **name**, **artist_credit**, **release_group**, **status**, packaging, **language**, **script**, **barcode**, comment, edits_pending, quality, last_updated |
| `release_gid_redirect` | **gid**, **new_id**, created |
| `release_country` | **release**, **country**, **date_year**, **date_month**, **date_day** |
| `release_unknown_country` | **release**, **date_year**, **date_month**, **date_day** |
| `release_status` | **id**, **name**, parent, child_order, description, gid |
| `release_label` | id, **release**, **label**, **catalog_number**, last_updated |
| `label` | **id**, gid, **name**, … |
| `release_group` | **id**, **gid**, name, artist_credit, **type**, comment, edits_pending, last_updated |
| `release_group_primary_type` | **id**, **name**, parent, child_order, description, gid |
| `release_group_secondary_type` | **id**, **name**, parent, child_order, description, gid |
| `release_group_secondary_type_join` | **release_group**, **secondary_type**, created |
| `medium` | **id**, **release**, **position**, **format**, **name**, edits_pending, last_updated, **track_count**, gid |
| `medium_format` | **id**, **name**, parent, child_order, year, has_discids, description, gid |
| `track` | id, **gid**, **recording**, **medium**, **position**, **number**, **name**, **artist_credit**, **length**, edits_pending, last_updated, **is_data_track** |
| `cdtoc` | **id**, **discid**, freedb_id, track_count, leadout_offset, track_offset (an array, `{150,16200}`), created |
| `medium_cdtoc` | id, **medium**, **cdtoc**, edits_pending, last_updated |
| `genre` | id, gid, **name**, comment, edits_pending, last_updated |
| `isrc` | id, **recording**, **isrc**, source, edits_pending, created |
| `language` | **id**, **iso_code_2t**, iso_code_2b, iso_code_1, name, frequency, **iso_code_3** |
| `script` | **id**, **iso_code**, iso_number, name, frequency |

Derived dump (`mbdump-derived.tar.bz2`, CC BY-NC-SA 3.0 US):

| Table | Columns |
|---|---|
| `tag` | **id**, **name**, ref_count |
| `recording_tag`, `release_tag`, `release_group_tag`, `artist_tag` | **entity**, **tag**, **count**, last_updated |

Cover-art dump (`mbdump-cover-art-archive.tar.bz2`, CC BY-NC-SA 3.0 US):

| Table | Columns |
|---|---|
| `cover_art_archive.cover_art` | **id**, **release**, comment, edit, ordering, date_uploaded, edits_pending, mime_type, filesize, thumb sizes (3) |
| `cover_art_archive.cover_art_type` | **id** (the image), **type_id** |
| `cover_art_archive.art_type` | **id**, **name**, … (`1` is `Front`) |

A release has a front cover when one of its images has type `Front`.

Notes:

- `recording_gid_redirect` and `release_gid_redirect` map merged MBIDs to the recording or release that replaced them.
  AcoustID links often still name a merged recording, so music-id follows these redirects (core data, CC0) instead of
  dropping those links.
- The release group's first release date isn't in a core table (`release_group_meta` is in the derived dump), so
  music-id works it out from the earliest `release_country` / `release_unknown_country` date of its releases. That
  keeps `group.first` CC0.
- `release_meta.cover_art_presence` is also in the derived dump; music-id uses the cover-art tables instead.
- A release's language is given as its ISO 639-3 code (`eng`), as taggers write it. The few languages without one give
  their ISO 639-2 code, and one with neither is left out. Its script is the ISO 15924 code (`Latn`).
- A track has its own MBID and its own artist credit, which can differ from its recording's (a live track credited
  to a guest, say). Taggers write both, so music-id keeps both.

### What music-id builds from it

Measured on the export `20261205-002220`, on an 8-core, 16-thread PC with 64 GB of memory:

- `mbdump.tar.bz2` decodes to 26.3 GB. music-id's bzip2 decoder cuts the file at each block's magic number and decodes
  the blocks on every core: 92 seconds for the whole file (284 MB/s out). On `mbdump-derived.tar.bz2` (2.9 GB out) it
  takes 10 seconds where `bzip2 -dc` takes 7 minutes, and its output matches `bzip2 -dc` byte for byte.
- The tables music-id reads end at `mbdump/track`, about 60% of the way into the tar; reading stops there.
- In the derived dump, `tag` comes after `recording_tag` and `release_group_tag`, so tag names are matched to genres at
  the end. Tag counts can be negative; only positive ones are kept.
- `release_label.catalog_number` holds `[none]` for "no catalog number": music-id leaves it out.

| | |
|---|---|
| Recordings | 41,250,494 |
| Releases | 5,986,825 |
| Tracks | 59,422,336 |
| Artists | 3,061,239 |
| Files built | 9.0 GB, of which the search files 1.3 GB |
| Time | 3.0 minutes, most of it decoding mbdump on all 16 threads; the cover-art index adds a few seconds |
| Memory at the peak | 14.6 GB (the working set, which counts the built files read back for the search files) |

The biggest files are the tracks (1.6 GB), the recordings (1.3 GB), the tracks' MBIDs (0.9 GB), the recordings' MBID
index with merged MBIDs (0.9 GB) and the strings (0.9 GB, each kept once). The ISRCs (6.7 million) and the artists' sort
names add under 0.1 GB beside their strings.

The search files key every recording and release by its title, cut to a base key (see the README), and by title and
artist together: the whole credit and each name in it. Each entry is a 64-bit hash of the key and the item, 12 bytes,
sorted by hash with the most released recordings first under each: 41.3 million by title (0.5 GB), 55.0 million by
title and artist (0.66 GB), 6.0 million releases by title and 7.8 million by title and artist (0.17 GB together).

The disc files (build format 5) add 63 MB: `discs.bin` (34.6 MB) holds the 1,440,232 links from disc IDs to mediums,
24 bytes each, from `cdtoc`'s 1,235,257 disc IDs; `toc-index.bin` (28.6 MB) the 2,383,706 CD mediums whose every track
has a length, 12 bytes each. The build with them took 265 seconds, with a peak working set of 13.9 GB: no more than
before.

Checked on every 200th row of `cdtoc` (6,177 discs), using each disc's table of contents as a ripper reads it:

| | |
|---|---|
| Disc ID made from the table of contents | the same as MusicBrainz's for 6,177 of 6,177 |
| Found by disc ID | 6,138 of 6,177 (99.4%; the rest are tied to no medium in the export). Median 0.003 ms, 99th percentile 0.03 ms |
| By track lengths alone, as if the disc ID weren't there | for the 6,024 whose own medium has every length: that medium first for 89.5%, in the top 25 for 95.9%; the first result of the same album (release group) for 94.8%. Median 0.7 ms, 99th percentile 4.1 ms, at most 26 ms (median 3,347 mediums of the length range compared) |

A guess by track lengths misses when MusicBrainz's lengths for the disc are more than 3 seconds off its own (4% of
those), and is often another pressing of the same album when it isn't the disc's own medium.

## AcoustID

### Where

`https://data.acoustid.org/`

- Folders by year and month: `/<yyyy>/<yyyy-mm>/<yyyy-mm-dd>-<table>-update.jsonl.gz`.
- Every folder has an `index.json` listing its entries, with each file's exact size:
  `[{"name":"2026-12-01-track-update.jsonl.gz","size":721249}, …]`.
- There is no full dump and no checksum file. A download is checked against the size in `index.json` and the gzip
  trailer (CRC-32 and length).
- Every day from 2011-08-19 to 2026-12-05 is there, 5,588 days with no gaps, and every day has all seven tables (an
  empty table is a 20-byte gzip file).
- Tables published: `fingerprint`, `track`, `track_fingerprint`, `track_mbid`, `track_meta`, `meta`, `track_puid`.
  music-id uses all but `track_puid`.

### Records

One JSON object per line. There is no operation field: each line is the row as it stands after that day's change,
inserts and updates alike. Fields that are false or null are left out (`disabled` appears only when true; `meta`
leaves out empty tags). No deletions appear in the sample day.

`fingerprint`: inserts only in the sample (12,955 rows, ids consecutive). No track is named here.

```json
{"id":100000001,"fingerprint":[-321664730,-272381642,…],"length":215,"created":"2026-12-03T00:00:17.458825+00:00"}
```

- `fingerprint` is Chromaprint's raw fingerprint as signed 32-bit integers: the same bits as `fpcalc -raw`, which
  prints them unsigned.
- About 7.9 values a second. AcoustID keeps at most 120 seconds: the longest in the sample has 948 values, the
  average 851.
- `length` is the song's length in seconds, not the fingerprint's.

`track`: an AcoustID. Inserts only in the sample.

```json
{"id":80000001,"gid":"00000000-1111-2222-3333-444444444444","created":"2026-12-03T00:00:17.458825+00:00"}
```

`track_fingerprint`: which track a fingerprint belongs to. One row per fingerprint in the sample, written when the
fingerprint is added. 2,521 of 12,955 attach a new fingerprint to an older track.

```json
{"track_id":80000001,"fingerprint_id":100000001,"submission_count":1,"created":"2026-12-03T00:09:35.542201+00:00"}
```

`track_mbid`: a link from a track to a MusicBrainz recording. The key is (`track_id`, `mbid`). 7,614 rows in the
sample: 6,627 new links, 429 updated, 558 disabled. 4,406 rows are about tracks older than that day.

```json
{"track_id":80000001,"mbid":"55555555-6666-7777-8888-999999999999","submission_count":2,"created":"2026-12-03T…"}
{"track_id":12000000,"mbid":"…","submission_count":0,"disabled":true,"created":"2011-09-02T…","updated":"2026-12-03T…"}
```

A link counts unless `disabled` is true. A later row for the same key replaces the earlier one.

`meta` and `track_meta`: tags submitted with fingerprints (track, artist, album, album artist, track and disc number,
year), with no link to MusicBrainz. AcoustID keeps each set of tags once (`meta`, by id), and `track_meta` counts how
often it was sent for each AcoustID; a later row for the same pair has a higher count. music-id answers with them
(`submitted`) only for an AcoustID with no MusicBrainz recording, about half of all fingerprints: nobody checks these
tags.

The replay keeps the text of every `meta` row in `acoustid/tags/` (blocks of about 64 KB, Brotli-compressed, found
by a location in `state/meta-locations.bin`), and for each AcoustID track only its best set in
`state/track-tags.bin`: the one with the highest count, the older on a tie. That rule doesn't depend on the order rows
come in, so a replay made by an older music-id reads the tags of the days it already replayed afterwards, from the
first day, and the index takes them all then. An AcoustID answers with the best set of the tracks merged into it (the
highest count of any one of them, not a sum). Each index keeps, in `tags.bin`, where its AcoustIDs' tags are; patches
and roll-ins carry them.

Measured on 2026-12-08, reading the tags of all 5,588 days into a replay made before them: 70 minutes on one thread
(10.2 GB of files from a hard disk), with 0.2 GB of memory. 183,904,551 sets of tags kept, in 3.4 GB; 59,723,293
AcoustID tracks with tags, every one with its text; `state/meta-locations.bin` 3.3 GB and `track-tags.bin` 0.7 GB.
Giving the index its tags (`tags.bin`, 0.9 GB) took 4 seconds. Of the 52,526,897 AcoustIDs with no link to
MusicBrainz, 44,335,919 (84%) have tags now.

Read again on 2026-12-08 keeping every `track_meta` row, every creation and `updated` time, and the tags exactly as
sent: 24 minutes (several days parsed at once), with 3.1 GB of memory at the peak, and the same counts.

**Nothing lost, checked.** Every key in AcoustID's own files of the last 30 days replayed (2026-11-06 to 2026-12-05),
taking its newest row, compared field by field with the replay's tables, the fingerprints' values decoded from the
archive: 446,358 fingerprints (their values, length, creation time and day), 355,951 tracks, 446,358
`track_fingerprint` rows, 275,229 links, 1,303,919 sets of tags and 1,674,110 `track_meta` rows, `updated` times
included. Not one differs.

**A day in music-id's own form** (`acoustid-yyyy-MM-dd.day`, see `CondensedDay`) holds every row of the day's six
tables: 26.3 MB for 2026-12-05 against AcoustID's 68.8 MB (38%), 23.7 MB for 2026-12-04 (39%), 72.1 MB for
2016-11-02 (39%), 1.74 GB for 2011-09-19 (38%). Replaying it gives the very tables replaying AcoustID's own files
gives; the tests check that byte for byte. Days aren't published, though: copies take each day after the base from
AcoustID itself, and the published base only spares AcoustID's server the almost two decades before it.

**A published base** (`music-id publish`), measured on the same data: the fingerprint archive, copied as it is, 154.1
GB; the replay's tables, 17.6 GB, stored with Brotli as 5.0 GB (`meta-locations.bin` to 8%, `fingerprints.bin` 25%,
`track-meta.bin` 28%, `tracks.bin` 63%); the submitted tags 3.9 GB, already compressed; the index 38.8 GB as 34.9 GB,
since its 30.8 GB of term lists don't compress. About 198 GB in all, against 431 GB of downloads and a replay of hours;
about 163 GB without the index, once copies can build it on an ordinary machine. Packing the tables took 25 minutes.
That's the download's size. On the publisher's own drive the archive isn't stored twice, because the published
archive's files are hard links to the data folder's, and its segments are never written again once made.

`track_puid`: old MusicDNS PUIDs. Not used.

### Sizes

Compressed, all days through 2026-12-05:

| Table | Total |
|---|---|
| `fingerprint` | 407.8 GB |
| `track` | 2.6 GB |
| `track_fingerprint` | 1.4 GB |
| `track_mbid` | 1.1 GB |
| `meta` | 5.8 GB |
| `track_meta` | 4.4 GB |
| `track_puid` (not used) | 0.2 GB |

- The largest day is 2011-09-19 at 4.6 GB, not counting `meta` and `track_meta`. The first weeks of 2011 run 1.5 to
  4.6 GB a day.
- Recent days average 25 to 62 MB (2022–2026), up to about 300 MB.
- Fingerprint files gunzip to about 2.3 times their size (sample: 52.8 MB to 121.9 MB).

AcoustID's own figures for 2026-12-06: 77.1 million AcoustIDs, 95.2 million fingerprints, 23.6 million AcoustIDs
linked to 22.5 million recordings.

### Every day replayed

Measured on 2026-12-07 by replaying `track`, `track_fingerprint` and `track_mbid` for all 5,588 days, 2011-08-19 to
2026-12-05 (6 minutes). The 2011, 2016 and 2026 files all have the record shapes shown above.

| | Count |
|---|---|
| Fingerprints (`track_fingerprint` rows) | 95,222,388, as AcoustID's own figure |
| … naming a merged track | 5 |
| … moved to another track by a later row | 0 |
| Merged tracks (`new_id`) | 947,381, with 4 chains (a merge into a track merged itself) |
| Link keys (`track_mbid`) | 28,752,385 |
| … written again later | 1,218,929: 67,826 disabled later, 177 enabled again |
| … on a merged track | 99 |
| Enabled links, after merges | 26,971,769, on 23,626,329 AcoustIDs, as AcoustID's figure |
| Tracks with fingerprints | 76,153,216 |
| **Fingerprints on a linked AcoustID** | **38,586,918 (40.5%)** |
| Fingerprints per AcoustID | 1: 64.9 M; 2–4: 10.4 M; 5–19: 763 k; 20+: 30.9 k; at most 595 |

So when tracks are merged, AcoustID moves their fingerprints to the surviving track without writing new
`track_fingerprint` rows. The few that still name a merged track, and links on merged tracks, are followed to the
surviving track when the index is built.

### What this means for building

- A fingerprint's track comes from `track_fingerprint`, not from the fingerprint record, and links are often added
  years later to old tracks (4,406 rows on the sample day). So music-id keeps and indexes every fingerprint, under the
  AcoustID it ends up on after merges: a lookup finds the AcoustID even before it links to MusicBrainz, and a link
  added later only changes what the AcoustID answers with.
- Merges and disabled links are applied when the index is built, from the newest row of each key, so a day's files can
  be applied again (after a stop) with the same result.

### What music-id builds from it

The replay rolls every day into music-id's own tables, keeping the newest row of each key, and nothing else is lost
but older versions of rows, the JSON text and parts of a second:

- `acoustid/state/`: every track (with its merge and creation time), every fingerprint (its track, submission count,
  song length, creation times and place in the archive) and every link (submission count, created, updated, disabled),
  indexed by AcoustID's own ids;
- `acoustid/archive/`: every fingerprint's values, in about 14 bits a value instead of 32. Each is decoded again and
  compared value by value before it's written, and a mismatch stops the build. The codec's probability table was
  measured once on 43,785 fingerprints of 2011, 2016 and 2026, and ships in the program;
- `acoustid/index/`: every fingerprint, under its AcoustID after merges, with each one's query terms (as AcoustID
  takes them) in Elias-Fano lists, and the recordings each AcoustID links to (none for about 60% of fingerprints).
  Index format 3, which reads format 2 as it is; format 1 held only the fingerprints of linked AcoustIDs, and is built
  again;
- `acoustid/state/changes/`: for each batch of days, the ids its rows touched (tracks, fingerprints, links), kept until an
  index holds them all;
- `acoustid/index/<day>/update-*.bin`: beside each index, what a patch needs to find what a change touches without
  reading every table: the index track every AcoustID resolves to, the doc of every fingerprint, every enabled link
  before links were combined, and the fingerprints and links that resolve to nothing yet. The server doesn't read them;
- `acoustid/index/<day>/patch-<day>/`: the days since the index was built: the new docs and their lists, the AcoustIDs
  that are new or answer differently now (merged, or links added, changed or disabled), the index's docs no longer
  searched or now under another AcoustID, and the index's AcoustIDs the patch answers for now; and for rolling it in,
  the links before combining of each AcoustID answered again, and what's kept but not indexed;
- an index a patch was rolled into (format 3) keeps the docs, AcoustIDs and links the patch replaced, numbered as they
  were, and lists them in `dead.bin` and `dead-tracks.bin`. Its `manifest.json` names the segments of term lists it
  reads, which stay in the folders of the indexes and patches that wrote them: those folders are emptied of all but
  their lists. Format 2 is format 3 without these.

The replay saves its progress after each batch of about 4 GB of files and continues from there after a stop. After each
replay the index is patched: the patch is made again, beside the one in use, from the ids the days since the index
touched, and only new fingerprints are read from the archive. A patch answers exactly as an index built in full from
the same days; the tests check that on made-up days with merges (chains of them too), fingerprints sent again, changed
or moved, links disabled and enabled again, and rows naming tracks that come later. A patch can't follow a merge being
undone; then the index is built in full. Once a patch reaches 0.25% of its index, it's rolled into a new index: the
tables are copied with the patch applied, the AcoustID tracks are followed again from the replay for the tables a patch
needs, and the term lists stay where they are, as segments. The tests roll in four times over, and each time check the
new index against one built in full from the same days: the same fingerprints searched, with the same values, AcoustID
and recordings; every AcoustID track answered by the same AcoustID with the same links; the same fingerprints and
links left loose; and the same answers.

Matching follows AcoustID's: the same 120 query terms, up to 20 candidates sharing more than a tenth of the best one's
terms, songs within 7 seconds of the asked duration, the same score (best alignment within 80 values, bit errors over
the overlap, scaled down for fingerprints with few distinct values), above 0.4. It's written in C# from the behaviour of
AcoustID's PostgreSQL functions, including their quirks.

Measured on AcoustID's first 7 days (2011-08-19 to 2011-08-25, 9.9 GB, the heaviest), on the same 16-thread PC, with
index format 1 (linked AcoustIDs only):

| | |
|---|---|
| Fingerprints | 2,317,843, of which 1,183,372 (51%) on a linked AcoustID |
| Time | 1.8 minutes: 1.4 replaying (about 7 GB of files a minute), 0.3 indexing |
| Archive | 3.7 GB, 1,606 bytes a fingerprint |
| Tables (`state/`) | 1.3 GB, most of it room for the ids still to come |
| Index | 738 MB: lists 375 MB (2.6 bytes per term), list lengths 268 MB (fixed), the rest 94 MB |
| Memory at the peak | 5.3 GB, while indexing |
| Lookups | 2,000 fingerprints of 2011-08-22: each linked one finds itself, scoring 1.000, and 0.909 or more with a bit wrong in a third of its values. Median 0.4 ms, 99th percentile 2.0 ms |

Fingerprints in some early days run to hours: one took more than 64 KB encoded. The archive allows up to 1 MB each.

All 5,588 days (2011-08-19 to 2026-12-05, 407.8 GB of files), replayed onto a hard disk and indexed with format 2
(every fingerprint), measured on 2026-12-07:

| | |
|---|---|
| Fingerprints | 95,222,388, on 76,153,226 AcoustIDs; 26,971,769 links |
| Time | 2 h 40 min replaying; 54 minutes indexing (35 reading the archive in order, 18 writing the lists) |
| Archive | 154.1 GB |
| Tables (`state/`) | 7.3 GB |
| Index | 36.1 GB: lists 30.9 GB (11.4 billion terms, 2.7 bytes each), docs 2.3 GB, AcoustIDs 2.1 GB, links 0.5 GB, list lengths 0.3 GB |
| Memory at the peak | 38.5 GB, while indexing |
| Lookups | 54 songs fingerprinted with Chromaprint's `fpcalc` from a music library: each found, with a recording of the file's own title first for 53 of them, scoring 0.90 to 1.0. Over HTTP with the index on a hard disk: median 10 ms once read into memory, about 1 s before |

Every fingerprint the lookups matched decodes to exactly the values in AcoustID's own files, and scores the same.

The patch, measured on 2026-12-08 with the same data: an index built through 2026-12-04 (40.6 minutes onto an SSD),
patched with 2026-12-05 (15,236 new fingerprints, 11,587 AcoustIDs and 6,608 links touched) in 2.5 seconds after the
replay's tables were open (8 more), using 5.5 GB at its peak; the patch is 184 MB. 654 lookups (the 54 songs, and 300
stored fingerprints, whole and with bits wrong) answered the same from it as from the index built through 2026-12-05.
Warm, a lookup took 3.2 ms with the patch and 3.1 ms without. Adding the patch tables to an index built before them
took 42 seconds.

Rolled in, also on 2026-12-08: 35 seconds, with 1.4 GB of memory at the peak (4.6 GB counting the replay's tables,
read from their files). The new index holds what the index built through 2026-12-05 holds, to the number: 95,222,388
fingerprints, 76,153,226 AcoustIDs, 26,971,769 links, 11,412,418,233 terms. The same 654 lookups answered the same
from both, and a warm lookup took 2.9 ms from its two segments. The merge it replaced wrote every list again: 8.6
minutes and 22.7 GB.
## Licenses

Each project's own words: the `COPYING` file inside each MusicBrainz export file, MusicBrainz's
[data licenses](https://musicbrainz.org/doc/About/Data_License), and AcoustID's [license page](https://acoustid.org/license)
(checked 2026-12-06).

| Source | License | Credit |
|---|---|---|
| MusicBrainz core data (`mbdump`) | [CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/) | none required; music-id names MusicBrainz anyway |
| MusicBrainz tags and genres (`mbdump-derived`), cover-art index (`mbdump-cover-art-archive`) and every other export file | [CC BY-NC-SA 3.0 US](https://creativecommons.org/licenses/by-nc-sa/3.0/us/) (the `COPYING` says "3.0 US") | MusicBrainz, the MetaBrainz Foundation, `https://musicbrainz.org` |
| AcoustID: `fingerprint`, `track`, `track_fingerprint`, `meta`, `track_meta`, `track_puid` | [CC BY-SA 3.0 Unported](https://creativecommons.org/licenses/by-sa/3.0/) | AcoustID and its contributors, `https://acoustid.org` |
| AcoustID's MusicBrainz–AcoustID mapping (`track_mbid`) | [CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/) | none required; music-id names AcoustID anyway |

So a fingerprint answer mixes CC BY-SA (the fingerprint and its AcoustID) with CC0 (the link to MusicBrainz and the
MusicBrainz data), plus CC BY-NC-SA for genres and the front-cover flag.

← [Messages](messages.md) · [Contents](README.md)

<!-- strongthium-links -->

---

<p align="center"><sub>
<b>Strongthium open-source tools:</b> <a href="https://github.com/strongthium/cd-keeper">CD Keeper</a> · <a href="https://github.com/strongthium/emudhra-security-patch">eMudhra Security Patch</a> · <a href="https://github.com/strongthium/folder-size">Folder Size</a> · <a href="https://github.com/strongthium/health-reminder">Health Reminder</a> · <a href="https://github.com/strongthium/host-dossier">Host Dossier</a> · <b>Music ID</b> · <a href="https://github.com/strongthium/outbound-watch">Outbound Watch</a> · <a href="https://github.com/strongthium/paste-file">Paste File</a> · <a href="https://github.com/strongthium/raw-convert">RAW Convert</a> · <a href="https://github.com/strongthium/video-dispatch">Video Dispatch</a> · <a href="https://github.com/strongthium/webdav-server">WebDAV Server</a> · <a href="https://github.com/strongthium/which-windows">Which Windows</a> · <a href="https://github.com/strongthium/word-link">Word Link</a><br>
<b>More from Strongthium:</b> <a href="https://strongthium.com/linux-server-firewall">Guard</a> · <a href="https://strongthium.com/self-hosted-mail-server">Mail</a> · <a href="https://strongthium.com/self-hosted-live-chat">Chat</a> · <a href="https://strongthium.com/windows-ssh-client">Remote</a> · <a href="https://strongthium.com/twilio-sms-desktop-app">SMS</a> · <a href="https://strongthium.com/time-tracking-invoicing-software">Work</a> · <a href="https://strongthium.com/windows-registry-editor">Registry</a> · <a href="https://strongthium.com/cfml-server">DotCF</a> · <a href="https://strongthium.com/self-hosted-music-server">Music</a> · <a href="https://strongthium.com/video-conferencing-dial-up-modem">Convey</a><br>
<a href="https://strongthium.com">Strongthium Labs</a> · Take back control of your internet.
</sub></p>
