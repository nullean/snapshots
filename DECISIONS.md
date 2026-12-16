# Decisions

Non-obvious choices, newest last. Each says what was chosen, and why when the why is not obvious.

## Fixed at the start

- Name `Nullean.Snapshots`, CLI command `snap`, MIT. .NET 10.
- Built on AwesomeAssertions.
- Never auto-accept. Accept with `snap accept` or `SNAPSHOT_ACCEPT=1`; with `CI=true` nothing is ever accepted.
- We own the JSON/YAML tree diff. `SystemTextJson.JsonDiffPatch` is a test-only oracle, never a runtime dependency.
- The CLI is a native AOT dotnet tool and works on files only; it references no format package. Two exceptions:
  `snap journey run` references `.Browser` and starts Chrome (see "Browser"), and `snap http run` references `.Http`
  and sends HTTP requests (see "HTTP").
- Libraries are AOT/trim-clean. AngleSharp, the one suspect, turned out clean too (see "HTML").

## Where snapshots live

Verified snapshots sit in one folder per test project, mirroring the test file's folder:

```
{ProjectDir}/.snapshots/{test file dir relative to the project}/{RuntimeClass}/{Method}[.{name}][.{argsHash}].verified.{ext}
```

- **One folder per project, not one next to each test file.** Source folders hold only source, a pull request's
  snapshot changes sit under one prefix, and orphan detection compares one tree.
- **Mirrored by the test file's folder, not its namespace.** The folder is always known from `[CallerFilePath]` and
  the project directory, with or without the TUnit adapter, and it matches what people see. Moving a test file
  orphans its snapshots; `snap orphans` reports that.
- **A folder per runtime class.** `[InheritsTests]` reuses method names across derived classes, and the call site's
  `[CallerFilePath]` is the base class's file, so the runtime class name is what keeps them apart.
- **`.snapshots`, a dot folder.** Configurable through the `SnapshotsDirectory` MSBuild property.

Received snapshots never go into the source tree:

```
$(ArtifactsPath)/.snapshots/received/{Project}/{same relative path}.received.{ext}    when ArtifactsPath is set
{ProjectDir}/obj/snapshots/received/{same relative path}.received.{ext}              otherwise
```

- Both are already ignored in essentially every .NET repository, so adopting the library needs no `.gitignore` change,
  a received file cannot be committed by accident, and CI that uploads `artifacts/` gets received files for free.
- Verified and received paths map to each other by swapping the prefix.
- Under the artifacts path the folder is `.snapshots/received`, so the received tree mirrors the checked-in
  `.snapshots/` by name. The `obj/` fallback keeps `snapshots/received`.
- Each received root holds a `.snapshots-project` marker, written with the first received file: `key=value` lines
  `project=` (the project name) and `verified=` (the verified folder, relative to the marker's folder, `/`
  separators). It is how the CLI finds verified files for a received tree without evaluating MSBuild.

**Key.** `{Project}/{relative dir}/{Class}/{Method}[.{name}][.{argsHash}]`, with `/` separators on every OS. The CLI
takes a full key, any unique suffix, or a glob. Keys are path-qualified because filename-only keys collide across
folders.

## MSBuild integration

Core ships `buildTransitive/Nullean.Snapshots.targets`, so every package that depends on core brings it along:

- `SnapshotsDirectory` (default `$(MSBuildProjectDirectory)/.snapshots`)
- `SnapshotsReceivedDirectory` (default as above: `$(ArtifactsPath)/.snapshots/received/$(MSBuildProjectName)` when
  `ArtifactsPath` is set, else `$(MSBuildProjectDirectory)/obj/snapshots/received`)
- `SnapshotsIncludeInProject` (default `true`): adds the verified files as `None` items so they show in the IDE even
  though default globbing skips dot folders. Set it to `false` to opt out.
- The project directory, project name and both directories are written into `[AssemblyMetadata]`, so a test run
  never has to guess a root. Without them (a test assembly built some other way) the fallback walks up from
  `[CallerFilePath]` to the nearest `*.csproj` and uses `.snapshots/` and `obj/snapshots/received/`.

## CLI discovery

`snap` does not glob for snapshot folders. From the working directory (or `--root`) it probes
`artifacts/.snapshots/received/*/` and `.artifacts/.snapshots/received/*/`, then each directory holding a `*.csproj`
for `obj/snapshots/received/`, skipping `bin`, `obj`, `node_modules` and every dot folder (`.git` included) while
walking. Each received root's `.snapshots-project` marker names its verified folder, and each received file maps back to
its verified file by the prefix swap. Half-written `*.tmp` files are ignored.

- **Keys on the command line:** a full key, a unique suffix that starts at a `/` (`RendersTable`,
  `HtmlTests/RendersTable`), or a glob where `*` stays within a segment and `**` crosses them. An ambiguous suffix is a
  usage error that lists the candidates; a glob may match many.

## Running tests

- **Identity.** With `Nullean.Snapshots.TUnit` the class folder is the runtime class, so `[InheritsTests]` keeps
  derived classes apart; the file name gets an eight hex digit FNV-1a hash of the class and method arguments' invariant
  text when there are any. The TUnit package registers itself from a module initializer it compiles *into the test
  project* (`buildTransitive`), because a module initializer in the package's own assembly runs only once something
  touches that assembly. `SnapshotsTUnitAutoRegister=false` opts out. Without the adapter the class folder is the test
  file's name and data-driven cases cannot be told apart.
- **Injected fixtures are not arguments.** When TUnit reports that a side's arguments (`Metadata.ClassDataSource` or
  `.MethodDataSource`) came from a `ClassDataSource` attribute, any arity, that side is left out of the hash. A
  `ClassDataSource` constructs an instance of a type; it is a dependency, not data, and it would only be hashed through
  `ToString()`, its type name, so moving the fixture's namespace would orphan every snapshot of the class (#13).
  Detected from TUnit's metadata rather than a flag or a "skip objects without `ToString()`" rule, which would rename
  existing data-driven snapshots and guess where TUnit knows. One exception: when the same level declares more than one
  data source (two `ClassDataSource` attributes make two variants of each test), the arguments stay in, because the
  injected instance is all that tells the variants apart. The count comes from `GetCustomAttributes` on the class and on
  the method (reached through its first parameter); TUnit's own attribute list collapses attributes of the same type.
- **Duplicates.** A key is owned by the first test id and call-site line that uses it in the run. Another owner fails
  with "pass a name"; the same owner again (a retried test) is fine.
- **Deterministic builds.** A `[CallerFilePath]` like `/_/tests/Acme.Tests/Rendering/X.cs` is mapped back by matching
  its leading folders against the end of the project directory from the assembly metadata.
- **Snapshots of a file.** `Snapshot.MatchFile` keys a snapshot by a source file instead of the calling test:
  `{Project}/{dir}/{file name without extension}`, the file's place in the project. It exists for browser journeys,
  which a test and the CLI both run and must compare against one verified file. A relative path resolves against the
  test project's directory; a file outside the project is an error rather than a key that could collide. The calling
  test still owns the key for the duplicate check and still supplies the `--treenode-filter` line; without a test the
  message leaves that line out.
- **Runs never prune.** The lost first version deleted stale received folders at the start of a run, which raced with
  parallel tests writing into them. A passing assertion deletes only its own received file; cleaning up is
  `snap reject`'s job.
- **Scrubbers are opt-in**, globally (`SnapshotDefaults.AddScrubber`) or per call. Line endings are always normalised;
  that is not a scrubber.
- **`Scrubbers.Values`** matches ordinally and by whole word, tries longer values first, and reads its set when created. A set known
  only at test time cannot be a regex the author writes, and numbering reuses what `Guids` does. Case-sensitive, unlike `Guids`, because
  `Repo` and `repo` can be different repositories.
- **`Forbid` is a guard, not a scrubber.** It checks the scrubbed value and the verified file (a secret already committed is caught), fails
  before a received file is written (a forbidden value must not land on disk, where `snap` and CI artifacts would carry it), reports line
  numbers only, and cannot be accepted away. The default list ignores `IgnoreDefaultScrubbers`, since turning scrubbers off is not
  permission to leak. The values are held internally and never exposed through a property.
- **`NameReplacesArguments`** is an option, off by default, not a change to the key. The hash exists so that data rows never collide without
  the author doing anything; dropping it silently would rename every existing file and let two rows with one name overwrite each other.
  With the option a name is required and a collision is the usual duplicate-key failure. It is a per-call option because only the call knows
  which argument is the case name; a TUnit attribute would tie it to one runner.
- **Message caps.** At most 20 differences and 80 lines. A difference that does not fit in the remaining lines is
  left out whole rather than cut mid-hunk, except a first difference longer than the cap on its own, which is cut so
  something shows. Either way it counts in "(+N more, see received)".
- **AwesomeAssertions.** The message is passed as a `{0}` argument with a verbatim value formatter, because 9.x reads
  braces in a format string as placeholders. `because` is placed in the first line by the library, not by
  AwesomeAssertions' `{reason}`, so the template stays one shape. Object snapshots (`ObjectAssertions`) wait for
  `.Json`, which owns serialisation.

## HTML

- **One package, assertions included.** `Nullean.Snapshots.Html` holds the format and its AwesomeAssertions
  extensions (`MatchHtmlSnapshot`, `BeHtml`, `ContainHtml`, `NotContainHtml`) and depends on
  `Nullean.Snapshots.AwesomeAssertions`. Putting `BeHtml` in the AwesomeAssertions package, as the brief had it, would
  make every user carry AngleSharp. `MatchHtmlSnapshot` rather than a `MatchSnapshot` overload, which would be
  ambiguous with the text one when called without arguments.
- **AngleSharp tracks the latest release**, like every other dependency. It used to be held at 1.7.2 so a consumer that
  pinned it (docs-builder) was not pulled up; the dependency bump of 2026-11 moved it to latest, and consumers move with it.
- **AOT-clean after all.** AngleSharp (1.7.2 when checked) and AngleSharp.Diffing 1.1.1 publish with native AOT without a single trim or
  AOT warning (spiked on osx-arm64, the binary parsed, printed and diffed). The package sets `IsAotCompatible`.
- **The pipeline:** parse, `Select(css)` (the body by default), `Remove(css)`, `RemoveAttributes(patterns)` with `*`
  wildcards on every element or `RemoveAttributesFrom(css, patterns)`, `Transform(Action<IElement>)`, then
  AngleSharp's `PrettyMarkupFormatter` with tabs and `\n`. docs-builder's leading-H1 strip and its
  `section#elastic-docs-v3` selector stay in docs-builder, as a transform and a select.
- **Top-level text is printed, escaped.** docs-builder printed only the root's element children, silently dropping
  text between them. Whitespace-only text is still dropped; other text is printed through the formatter's escaping,
  which a property test showed is needed (`&lt;a` printed raw reparsed as a tag).
- **Comparison is structural.** Two pretty texts match when AngleSharp.Diffing finds no difference, so a whitespace
  change never fails and a passing compare never rewrites the verified file. Each difference is docs-builder's
  `HtmlDiffString` label, then the expected and actual node, cut after six lines; a line diff of the pretty HTML
  follows within the same 80-line cap.
- **`ContainHtml` ignores indentation**, as docs-builder's did: both sides are pretty-printed and tabs removed, so a
  fragment matches wherever it is nested.

## Trees and JSON

- **Numbers keep their text.** A scalar number holds its source text; equality goes through `NumberValue` (sign,
  significant digits, exponent), never `double`, so `1 == 1.0 == 10e-1`, `-0 == 0`, and integers past 2^53 still
  compare exactly. `StrictNumbers` compares kind and text instead. NaN equals NaN: it is a value in a snapshot.
- **Equality is the diff finding nothing.** `TreeDiffer.DeepEquals` follows the same options, ignored paths and
  null-as-missing included, and a CsCheck property holds the two together. The structural hash used to bucket the LCS
  only ever rules equality out; with ignored paths or null-as-missing it falls back to the node type, so it stays
  sound.
- **Sequence alignment** is the LCS of equal items read from the front, matches first; above `CellCap` (4M cells) it
  is positional. In a gap between matches the i-th unmatched verified item pairs with the i-th unmatched actual item
  when they are similar (same node type; a shared equal entry or item; scalars always). A moved item reads as
  missing plus unexpected: its two places always fall in different gaps, since two equal items in one gap would have
  lengthened the LCS. (The pairing still refuses equal items, defensively; mutation testing confirms that guard is
  unreachable.)
- **Paths:** `$`, `.key` for identifier keys, `["quoted"]` otherwise, `[n]`. A paired item at a different index reads
  `$[1].v (actual $[2].v)`. Unexpected items carry their actual path. Ignore patterns add `.*`, `[*]` and `..key`.
- **Ordering** of differences follows the traversal: verified keys in order, then keys only in actual; within a
  sequence, by position along the alignment. It never depends on hash or dictionary order.
- **Messages** are one line per difference, paths padded to the widest of the first 20 (at most 40 columns), and
  missing or changed values point at the verified file: `(verified.json:14:5)`. Long or multi-line strings show the
  first differing line. Columns count characters, not UTF-8 bytes.
- **JSON** is parsed with `Utf8JsonReader` (depth 256); a property repeated in one object is an error. It is stored
  with two-space indentation in its original property order, numbers as written and non-ASCII text unescaped. An
  invalid verified file is a difference, not an exception.
- **Object snapshots** live in `.Json` (`ObjectAssertions.MatchJsonSnapshot`), with a `JsonTypeInfo<T>` overload for
  AOT and a reflection overload marked `RequiresUnreferencedCode`. `JsonSerializerOptions.Default` unless given.
- **Oracle:** `SystemTextJson.JsonDiffPatch` (`DeepEquals`, semantic) is a test-only reference. It compares numbers as
  doubles, so the agreement property leaves out numbers past double precision; our exact comparison is covered by
  example tests.

## YAML

- **SharpYaml for syntax only.** Its event parser (`Parser.CreateParser`) gives events with 0-based marks, anchors and
  tags; the tree, positions (made 1-based), anchors and merge keys are built here. It publishes with native AOT
  without warnings, so `.Yaml` is `IsAotCompatible`.
- **Our own YAML 1.2 core schema.** SharpYaml's `CoreSchema` keeps YAML 1.1 rules: it types `1_000` and `0b101` as
  integers and `017` as a float. The 1.2.2 regexes (§10.3.2) are short, so they are written out: `null`/`Null`/`NULL`/
  `~`/empty, `true`/`True`/`TRUE` and the falses, decimal, `0o` and `0x` integers, floats with `.inf` and `.nan`;
  anything else plain is a string, and `yes`, `on`, `1_000` are strings. Octal and hex integers carry their decimal
  value so `0x1F` equals `31`. Quoted and block scalars are strings; `!!str`, `!!int`, `!!float`, `!!bool`, `!!null`
  tags apply; local tags (`!foo`) are typed as if untagged.
- **Merge keys:** only a plain `<<` merges. Explicit keys win over merged ones, the first of several merged mappings
  wins, and merged entries take the place of the `<<` key. Aliases are the anchored node itself. Anchors do not
  cross documents.
- **Errors:** a repeated key in one mapping, a non-scalar key, an alias without an anchor and a merge of a non-mapping
  are `FormatException`s, as invalid YAML is.
- **Documents.** An empty stream is null. A stream of several documents compares document by document by position,
  with paths `$doc[n]...`: they are separate files in one, not items to align.
- **Stored verbatim.** `MatchYamlSnapshot` stores the text as given (comments and layout survive) after the usual
  line-ending normalisation, and invalid YAML fails the assertion before anything is written.

## Review and orphans

- **The run manifest** (`.snapshots-manifest` in each project's received folder) lists, sorted, the verified files the
  latest test process touched, under a header with its start time. Touching is a lock-free `ConcurrentDictionary`
  add with no IO; the file is written once, on `ProcessExit`, replacing the previous run's, together with the
  received folder's marker so the CLI finds projects that had no failures. A run that crashes before exiting leaves
  the previous manifest. Writing it never throws.
- **`snap orphans`** lists verified files the manifest does not name and exits 1 when there are any; `--delete`
  removes them and is the only command that deletes verified files. A filtered run produces false orphans, so the
  output says to run the whole suite first. A project without a manifest is reported on stderr and skipped.
- **A partial run says so.** `SnapshotDefaults.MarkRunPartial(reason)` makes the manifest carry a `# partial run: <reason>` line
  (the first reason wins), and `snap orphans` treats that project like one without a manifest: a note on stderr, no orphans
  reported, no `--delete`. The alternative, not writing the manifest, would leave the previous run's list in place, and the
  stale-file clock (#38) reads the manifest too. A runner that selects tests knows it did, so callers never have to decide
  how to run a part of a suite safely; `Nullean.Snapshots.TUnit` does this for a filter and for skipped tests.
- **Who marks a run partial.** The runner that selects tests, never the project. `Nullean.Snapshots.TUnit` reads the process's
  command line in its module initializer and marks the run when a Microsoft.Testing.Platform filter option is present
  (`--treenode-filter`, `--filter-uid`, `--filter`); the journey and `.http` `SkipReason` methods mark it when they skip
  one, since a skipped file leaves its verified snapshots untouched. A plain `[Skip]` test does not: the library cannot tell
  whether it would have used a snapshot, and marking it would turn off orphan checks for every suite with one.
- **A verified file written after the run started is never an orphan of it.** A snapshot accepted or added after the run
  was not left unused by it. The cost is that a dead snapshot someone edits after a run waits for the next run.
- **`snap review`**, also bare `snap`: each pending snapshot with its diff, then accept, reject, skip or quit.
  Unknown answers are asked again; the end of input means quit. On a terminal it reads single keys; with redirected
  input one answer per line, so it can be scripted and is smoke-tested in CI. It exits 1 while anything is left
  pending.
- **Colour and pictures** only in `snap review`, only when stdout is a terminal, `NO_COLOR` is unset and `TERM` is not `dumb`. A pending PNG
  is drawn there (its diff's zoom, else its diff, else the received image; `TerminalPicture`, shared with `snap journey compare`): the same
  places where colour is already allowed, so test failure messages, `snap diff` and every other command stay plain text.
  Failure messages and every other command stay plain.
- **No locks.** `SnapshotDefaults.AddScrubber` is a copy-on-write compare-and-swap loop; reads are a volatile read.

## Documentation

- **Built like nullean/curb's and argh's:** a `docs/` docset built by the `elastic/docs-builder` action with the
  design-system layout (`FEATURE_NAVIGATION_PREVIEW`), then `scripts/docs-finish.sh` appends the theme to the emitted
  `ds.css`, puts the header lockup in (`scripts/docs-pages.py`, copied from curb), copies the fonts and replaces
  `index.html` with the hand-written landing page. Published to GitHub Pages at `snapshots.nullean.net` (Pages from
  Actions, custom domain set on the repository, TLS at Cloudflare as for curb).
- **Pull requests build the site** and upload it as an artifact; only pushes to main deploy.
- **The brand** ("Aperture", `docs/images/brand`, from the design kit): frost `#9FC9EA` for the approved baseline and
  lime `#C6DD7A` for what was added, a six-blade shutter iris around a lime point of light, and the `snapshots.`
  lockup. The docs theme is curb's with its palette remapped to these; warning colours stay amber. In the light theme
  the brand's `#2884CC` and `#A0C32D` are 3.8:1 and 1.9:1 on paper, so link and highlight text use `#1D6AA8` (5.4:1)
  and `#5B7413` (5.0:1); the frames keep the brand hues.
- **Inlined lockups.** The wordmark is live JetBrains Mono text, which an SVG cannot render with the page's fonts when
  loaded through `<img>`, so the landing page and the docs header (`scripts/docs-pages.py`) inline the animated
  lockup instead. The PNGs (NuGet icon, favicons, social card, README lockups) are rendered from the SVGs on a
  transparent canvas with JetBrains Mono embedded; the README uses absolute image URLs so it renders on nuget.org too.
- **`scripts/docs.sh` does not download docs-builder**: it takes `DOCS_BUILDER` or a `docs-builder` on the PATH.

## Binary snapshots

- **A second path, not a flag on the text one.** `Snapshot.Match(ReadOnlyMemory<byte>, BinarySnapshotFormat, ...)`
  shares key resolution, key claims, the manifest, accept modes and the message with text, but never scrubs or
  normalises: the bytes are stored exactly as given. A format's `Validate` throws before anything is written.
- **Attachments** are extra received files a format writes on a failure, such as a diff image, named
  `{name}.received-{suffix}` (`Draws.received-diff.png`). The dash keeps `.received.` out of the name, so discovery
  never lists one as pending. A format declares its suffixes up front, so a pass or an accept deletes stale ones without
  listing the folder; returning an undeclared one is an error. The message lists each under its label after
  `Received:`.
- **The CLI tells binary from text by content, as git does**: a NUL in the first 8000 bytes. It still references no
  format package, so a format from another package works too. A binary snapshot is accepted byte for byte (normalising
  line endings would corrupt it), `diff` and `review` show paths, sizes and attachments instead of a line diff, and
  accept and reject delete the attachments with the received file.
- **`.gitattributes`:** this repository's `*.verified.* text eol=lf` would have made git treat a `.verified.png` as
  text, so `*.verified.png` and `*.received.png` are marked `binary` after it. The image docs tell users with a
  similar rule to do the same.

## Images

- **Our own PNG codec, PNG only.** A decoder in managed integer code (zlib from `ZLibStream`, the five scanline
  filters, every colour type and depth, `tRNS`, Adam7) gives the same RGBA on every OS and architecture and adds no
  dependency. ImageSharp's Split License would pass on to users of an MIT package; SkiaSharp ships native binaries
  and decodes through platform code that can differ between machines. Every chunk CRC is checked; ancillary chunks
  and colour management are ignored; 16-bit samples keep their high byte, as stb_image does. 8192 × 8192 pixels at
  most, so 16-bit data stays within one array. Encoding (diff images only) is 8-bit RGBA with the Up filter and our
  own CRC table, rather than `System.IO.Hashing`.
- **The comparison is pixelmatch's** (ISC, Mapbox), ported: the YIQ distance with `35215 * threshold²` as the limit,
  anti-aliasing detection on the 3×3 neighbourhood with the "many siblings" test in both images, and translucent
  pixels blended over a background that varies by position. Two departures: the background pattern is keyed by pixel
  index (pixelmatch's byte offset is always even, so its red channel never varies), and the full delta is unsigned,
  since only pixelmatch's second diff colour used the sign. An edge that moves one pixel reads as anti-aliasing, as in
  pixelmatch; two pixels is a difference.
- **Allowance:** `MaxDifferentPixels` and `MaxDifferentRatio`, both 0 by default; with both set the larger applies,
  so setting one never makes the other stricter.
- **Regions** group differences by 8×8 cells that touch, diagonals included, so a changed word reads as one region
  rather than one per glyph, and grouping costs one pass over the cells.
- **Oracles:** PngSuite (free to copy, vendored with its licence) decoded by StbImageSharp, a C# port of stb_image,
  test-only like the JSON oracle. `Validate` decodes the whole actual image before anything is written, so it is
  decoded twice on a comparison; a screenshot takes far longer than that.

## Browser

- **The browser is Nullean.Cdp**, a CDP client in its own repository (nullean/cdp): no Playwright, no Node, no
  daemon, AOT-clean. Journeys are agent-browser's commands, so agents explore with agent-browser and write the steps
  down; Nullean.Cdp parses, runs and exports them. This repository only snapshots what a run reads. Its docs are at
  cdp.nullean.net.
- **A snapshot per journey file.** `Snapshot.MatchFile` keys it by the journey's path, so a test and `snap journey run`
  share `.snapshots/{dir}/{name}.verified.journey`. One transcript per journey, not a file per read: inserting a step
  is one inserted section, not renamed files.
- **The transcript:** a section per read, `## {normalised command}`, `url: {url}`, then the output. Snapshots print the
  accessibility tree as Nullean.Cdp prints it; every other read is quoted with `> ` on each line, so page text can
  neither start a section nor pass for a tree. Headings carry no line numbers.
- **Compared as trees.** The transcript parses into `[{step, url, tree | text}]`, a tree node into `{role, name,
  attrs, value, children}` with empty parts left out (short paths: `$[0].tree[0].children[3].name`), attribute flags as
  `true` and values as strings. TreeDiffer's LCS makes an inserted section or list item one difference. Positions point
  into the verified file, and the line diff follows within the usual caps. `.aria` is the same tree for one page.
- **Scrubbing:** the base URL's root becomes `{origin}`: the origin of an http(s) URL, the whole folder of a `file:`
  URL (which differs per machine).
- **A failed step fails the assertion** even when the partial transcript matches, with `Journey stopped at
  {file}:{line}: {command}` and the error first. The received file holds the reads before the failure.
- **One Chrome per test process** (`Lazy<Task<Browser>>`, disposed on `ProcessExit`), a context per journey.
  `JourneySnapshot.Find` lists `*.journey` under a project folder for a data source; the project comes from the
  assembly metadata the build targets write, else the nearest `*.csproj` above the caller.
- **`.Browser.Assertions`** holds `MatchJourneySnapshot` and `MatchAriaSnapshot`, apart from `.Browser`, so the AOT CLI
  references the runner without AwesomeAssertions.
- **`snap journey run`** compares through the same engine with no test identity. It never accepts (`SNAPSHOT_ACCEPT` is
  hidden from it and it says so) and never writes the run manifest: a run of some journeys would make every other
  snapshot look orphaned. The project is always the one holding the journey (walking up to its csproj), never the
  process's assembly; its received folder is the artifacts one when that already exists, else `obj/`. Globs skip
  `bin`, `obj`, `node_modules` and dot folders, since verified transcripts end in `.journey` too, and `**/` matches no
  folder as well. Exit codes: 0, 1 differs or a step failed, 2 usage or journey errors, 3 Chrome could not start.
- **A test case per journey file, from a data source, not a source generator.** `[JourneyFiles(folder)]`
  (Nullean.Snapshots.TUnit; `[SnapshotFiles(folder, pattern)]` underneath) yields a `SnapshotFile` per file whose
  `ToString` is its name, so cases read `Run(basket/empty)`. A generator emitting a `[Test]` per file was built and
  dropped: TUnit discovers tests with its own source generator, generators cannot see each other's output, and the
  generated tests compiled but were never discovered. TUnit's reflection mode would see them, but it costs the whole
  test project TUnit's AOT discovery.
- **Setup per folder:** a data source leaves out files under a folder that another data source of the same pattern
  names more specifically, found by scanning the test assembly's methods once (cached per assembly). That scan
  suppresses the trimming warnings, with the reason: test assemblies are not trimmed and TUnit keeps every test
  method. Each file thus belongs to one test, as `MatchFile`'s key ownership requires.
- **Options pass through to Nullean.Cdp:** `AllowedHosts`, `FileRoot`, `ArtifactsDirectory` and `Secrets` (the
  process environment when unset), and on the CLI `--allow`, `--file-root` and `--artifacts`.
- **Files a journey writes** (`screenshot`, `network har stop`) go into `Snapshot.ArtifactsDirectory(journey)` unless
  a folder is given: `{received}/{folder}/{name}.artifacts`, next to the received transcript, emptied before each run
  so nothing from an earlier run lingers. Inside the received folder, so the library still writes nowhere else. The
  `.artifacts` suffix keeps it apart from a test class's folder of the same name, whose received files emptying it
  would otherwise delete; class names have no dots. Only journeys with such a step get a folder. Discovery ignores the
  files in it, since only `.received.` names are received snapshots.
- **Checks belong in transcripts when their output is stable:** `a11y`, `links` and `network requests` print
  deterministic lists (same-site links and request URLs are scrubbed like everything else), `errors` an empty line or
  the errors. Raw `timings`, `vitals` and `metrics` change every run; with `--budget` they print only whether each
  reading is within its limit.
- **Assertions are not transcript.** An `expect` line (Nullean.Cdp 0.6) records nothing when it passes, so adding one to a
  journey changes no verified file, and a failure is an ordinary stopped step: `Journey stopped at {file}:{line}: expect …`
  and the assertion's own message, with the reads before it in the received transcript. Nothing in this repository is
  assertion-aware; `LiveJourneyTests` pins it (the live `shop.journey` carries `expect` lines and its verified transcript
  is unchanged; a failing assertion through `JourneySnapshot.RunAsync` and through `snap journey run`, exit code 1).
  The same holds for the assertions about the page rather than an element (Nullean.Cdp 0.7): `expect request` (a finished
  request matching a URL glob, with filters on method, status, and the request body's size and text) and `expect
  same-document`. `telemetry-journeys/telemetry.journey` runs both against `TelemetryServer`, a page that posts JSON to a
  collector after a short delay, as a browser telemetry SDK's batch processor does, and its verified transcript is only the
  final `errors` read; `cli-journeys/telemetry-fails.journey` pins the failure through both entry points. These journeys sit
  apart from `journeys/` because they need an HTTP server, where that folder's base URL is the `file://` site; a failure
  message shows a request body's size and never its text, so a payload with secrets does not reach a log or a received file.
  **An export started while the page unloads is invisible:** a `fetch` (keepalive or not) or `sendBeacon` in `pagehide` or
  `visibilitychange` reaches the server, but Chrome's DevTools protocol reports no request for it, to Nullean.Cdp or to
  Playwright (checked against a local server with both), so no journey can assert on it. The fixture therefore flushes on a
  timer while the page is alive. `open about:blank` is also refused by the journey runner ("about URLs are not allowed"),
  so leaving a page means opening another one.
- **Journeys on Playwright and Synthetics are documented, not owned here.** The npm package `@nullean/journeys` lives in
  nullean/cdp; its Playwright snapshot trees differ from Nullean.Cdp's, so a transcript is only ever compared from the .NET
  run.
- **`eval` and `wait --fn` are Nullean.Cdp's, not this repository's (#84).** Journey steps are parsed and run by
  Nullean.Cdp.Journeys, whose command types are fixed, so a step cannot be added here without forking the parser or
  breaking `ToAgentBrowserBatch` replay. They shipped in Nullean.Cdp 0.14.0 (nullean/cdp#70) and this repository took the
  pin. `eval` is a checkpoint, so its result is a transcript section like any read (`> ` quoted JSON, `undefined` when there
  is none, a promise awaited); the value is compared as text, so a result that is not stable has to be reduced in the
  expression itself (`.map(x => x.url)`, `.length`). `wait --fn` is not a read and leaves no section. The fixture is
  `site/api.html`, a page whose API exists only after a delay, which is what the `wait --fn` is for.

## File system access

All snapshot IO goes through `System.IO.Abstractions`, wrapped in `Nullean.ScopedFileSystem`:

- **Library:** scoped to the project's verified and received folders (`.snapshots` and `.artifacts` allowed as hidden
  folders, `.snapshots-project` as a hidden file). Finding the project (assembly metadata, the csproj walk-up, the
  `.git` lookup) reads outside that scope and never writes.
- **CLI:** scoped to `--root`. A marker whose verified folder lies outside the root is skipped with a warning instead
  of widening the scope, so a stray marker cannot point writes elsewhere.
- Writes are atomic: a temporary file in the same folder, then a move.
- **The one exception is inline snapshots** (see "Inline snapshots"): they edit a test's `.cs` file. The library does it
  only under `SNAPSHOT_ACCEPT=1` (never in CI), through a file system scoped to the test project's directory, and only
  for `.cs` files; the CLI only inside `--root`, and only for `.cs` files.

## Dependencies

- TUnit and AwesomeAssertions: the latest stable release only (1.78.0 and 9.6.0 at the start), with no older-version
  test matrix. Packages that depend on them carry that as their minimum.

## Repository

- **Plain `dotnet` commands in CI rather than curb's F# build project.** Curb's scripts exist for corpus gates this
  repository does not have; the pack matrix needs only `dotnet pack -r <rid>`. Revisit if the workflow grows logic.
- **Nightly properties.** `nightly.yml` runs the whole suite with `CsCheck_Iter=10000` on linux, windows and macos
  once a day (and by hand); pull requests run CsCheck's default 100. A failing property prints its seed: reproduce
  with `CsCheck_Seed=<seed>` and keep the case as a regression test.
- **CI split.** Pull requests build, test and pack the libraries on linux, windows and macos. Pushes to main, tags and
  manual runs also pack the native tool for every RID on a matching runner (including the arm64 runners), pack the
  root and portable `any` packages, and install the tool from a local feed on each OS to run `build/smoke-cli.sh`,
  installed and through `dnx`. A plain `dotnet pack` of the tool emits managed per-RID packages too; those are dropped,
  as curb does, so only the AOT ones ship.
- **Releasing.** Push a tag (`0.1.0-alpha.1`: MinVer takes the version from it), as nullean/entities and nullean/curb
  do. The `release` job runs for a pushed tag, needs every other job including the smoke tests, and checks that every
  package carries the tag's version. Pushing the tag is the release decision, so tag only what is meant to ship; a
  failed run is fixed and re-run (the pushes skip what is already there). It was a manual run on the tag until the
  repositories were aligned. The `release` environment has no reviewers (it stays because the nuget.org trusted
  publishing policy names it, and only tags may deploy to it). It publishes with nuget.org trusted publishing
  (`NuGet/login`, the org's `NUGET_USER`), so no API key is stored. The root tool package is pushed last, after the
  per-RID and `any` packages it points at. Once the packages are on nuget.org the job creates the
  GitHub release for the tag (`gh release create --generate-notes`, notes from the pull requests since the previous
  tag, the packages attached, a `-` version marked as a prerelease); the job needs `contents: write` for it.
- **No strong naming.** Nothing here needs it, and `InternalsVisibleTo` stays a plain assembly name.
- **Tests run on Microsoft.Testing.Platform** (`global.json` `test.runner`), so `dotnet test --project ...
  --treenode-filter ...` works, which the failure message prints.

## HTTP file parser

`Nullean.HttpFileParser` parses and runs `.http` files on its own, with no dependency on the snapshot packages and none
beyond the BCL; `Nullean.Snapshots.Http` will build on it. It packs its own README rather than the repository's.

- **The macOS job has failed in two different ways, and only one is ours.** (1) It never got a runner: no steps, an empty
  runner name, cancelled at exactly 15 minutes. That is GitHub's macOS pool being full (6 of the last ~30 macOS jobs);
  only a re-run helps. (2) It had a runner and the Test step ran until the job's timeout (6 jobs, cancelled at 1500 s),
  most likely the Chrome-driven tests (cdp's workflow records the same on small macOS runners, and runs browser tests on
  Linux only). That could not be confirmed: GitHub discards the log of a cancelled job. The Test step has its own 10-minute
  timeout so the next hang fails with its log. The browser tests are never skipped: without Chrome, or when it cannot be
  started, they fail (the runner images have Chrome, and a skipped test would hide exactly that).
  The timeout did not capture a log: on a later freeze the Test step ran 17 minutes past its 10-minute limit, so the whole
  VM stops answering and the agent cannot enforce it. Memory was ruled out as the obvious cause (five parallel Chromes
  became two with no change in peak memory). So on macOS the Chrome-driven tests run in their own job, `browser-macos`:
  still on macOS, still failing if Chrome is missing or cannot start, but outside the release job's `needs` and with
  `continue-on-error`, so a frozen runner cannot hold up a release or fail the workflow. Every other test project runs on
  every OS, one project at a time. This is also the experiment: if the gating macOS job still freezes without the browser
  tests, they were not the cause. Six runs of the change answered it: the gating macOS job (browser tests out) passed every time (77 to 120 s), and the
  browser job froze three times in six (the three that finished took 53 to 83 s), so the freeze is in the Chrome-driven tests.
- **The browser tests use two Chromes, not five.** Four `LiveJourneyTests` each launched their own, next to the one
  `JourneySnapshot` shares, and TUnit runs them in parallel. Three now run through the shared one; the accessibility-tree test,
  which needs a page, uses one shared browser of its own. Measured locally this cuts the Chrome instances running at once from
  5 to 2, but not the memory (about 3 GB either way: it is the concurrent pages and renderers), so it is **not** a fix for the
  macOS freeze; the hypothesis that five Chromes exhaust the 7 GB runner did not hold. What it plausibly helps is the other
  flake, Chrome not opening its DevTools port within 30 s when several start together. Evidence that the freeze is the whole
  VM and not one test: the Test step's 10-minute timeout did not fire on a macOS job that ran for 17 minutes.
- **No macOS job in `ci.yml`: a release waits for that workflow's run.** `main-green` waits for main's push run of `ci.yml`
  to finish, so any job in it gates and delays every release. The macOS job waited 75 minutes for a runner and then froze
  (the Test step's timeout did not fire), and the release sat behind it while Linux and Windows had passed in under a
  minute. All macOS work (tests, browser tests, the osx-arm64 AOT compile) moved to `macos.yml`, a red run on main to fix
  rather than a gate. The cost: a macOS-only failure no longer blocks a release; the release's own osx-arm64 AOT pack
  still has to compile. The macOS install-and-run smoke test was dropped (it needed the other packs' artifacts).
- **Test servers never share a port with a refusal test.** `TestServer.FreePort()` binds port 0 and releases it, so a port it
  returns can be handed to another test's server before the first test uses it. A test that expects a refused connection
  therefore uses `TestServer.RefusedPort` (port 1: well-known, outside the range ports are handed out from, refused on every
  platform) and never a released port; this was the intermittent `AConnectionFailureStopsTheRunAndKeepsEarlierExchanges`
  (`Succeeded` true: another test's server was listening on the "closed" port). A bound socket that never listens is not
  an alternative: it refuses on Linux but macOS drops the connection and the connect times out after about 8 s. A refusal
  is not instant everywhere either: Windows takes a few seconds to report one, so no test asserts how fast it is, only that
  it is a `ConnectionRefused` and not a timeout.
  `TestServer` itself picks another port if the one it chose is taken before it binds.
- **Dialect: the portable subset.** What Visual Studio 17.8+ and the VS Code REST Client share, plus JetBrains'
  script-free forms: `### name` separators, indented URL continuation lines, `$uuid`/`$random.uuid`/`$isoTimestamp`,
  `$env.NAME`, `@timeout` with a unit, multipart bodies mixing text and `< ./file` lines (joined with CRLF, as
  RFC 2046 needs). Custom `$datetime` formats are .NET format strings, as in Visual Studio (REST Client uses Day.js),
  and `iso8601` is .NET's round-trip format. `$randomInt` with no arguments is any non-negative `int`.
- **Refused, with the line and a reason:** JetBrains scripts (`> {% %}`, `< {% %}`, `> handler.js`) and `run`/`import`
  statements, because they need a JavaScript engine; response redirection (`>> file`), because the result holds the
  response; `@prompt`, because a run cannot ask; `$aadToken`, because it needs an interactive sign-in (use
  `{{$secret Name}}`); GraphQL, WebSocket and gRPC requests; cURL commands; XPath. Unknown `@directives` are plain
  comments, unknown `$dynamic` variables are errors.
- **Errors.** Parsing collects every problem and throws one `HttpFileParseException` listing them as
  `file:line: message`. `HttpFile.Validate` reports, without sending anything, variables used before their definition
  or never defined, references to requests that are not earlier in the file and missing body files. Resolution errors
  during a run name the line of the reference. A `{{` without `}}` on the same line is literal text.
- **`/`-relative URLs** resolve against `HttpClient.BaseAddress`, our extension: one file runs against a
  `WebApplicationFactory` client and, through `{{host}}`, against a real host. A URL with no scheme gets `http://`.
- **Redirects are followed by the runner,** because `AllowAutoRedirect` is fixed per handler and `@no-redirect` is per
  request. Up to `MaxRedirects` (10); 303, and 301/302 after a POST, become a body-less GET; `Authorization` and
  `Cookie` are not sent to another origin. Callers should pass clients with `AllowAutoRedirect = false`; a client that
  follows redirects itself makes `@no-redirect` ineffective, which is documented rather than detected.
- **Compression.** The runner's own client decompresses (`AutomaticDecompression = All`). For a caller's client, a body
  still carrying `Content-Encoding: gzip|deflate|br` is decoded by the runner (deflate with or without the zlib
  wrapper) and the exchange records the encoding it undid. Headers are kept as received.
- **Cookies.** The runner's own client keeps a cookie jar the runner manages, so `@no-cookie-jar` works per request. A
  caller's client keeps cookies as its handler does; the runner adds none, to avoid sending them twice.
- **`{{$secret Name}}`** is our extension: a secret from `HttpFileRunOptions.Secrets`, for values with no environment
  file entry (tokens a test fixture obtains, for example).
- **User secrets lookup.** For `AspnetUserSecrets`, `HttpFileRunOptions.Secrets` is asked first. Then the user secrets
  id comes from `UserSecretsId`, else from an attribute named
  `Microsoft.Extensions.Configuration.UserSecrets.UserSecretsIdAttribute` on `SecretsAssembly`, read through
  `CustomAttributeData` so no package is referenced, else from `<UserSecretsId>` in the nearest `*.csproj` above the
  `.http` file. `secrets.json` is read from `%APPDATA%\Microsoft\UserSecrets\{id}` on Windows and
  `~/.microsoft/usersecrets/{id}` elsewhere (the root is injectable) and flattened to `Section:Key`, case-insensitive,
  as Microsoft configuration does. Other providers (`AzureKeyVault`, `Encrypted`) come only from `Secrets`.
- **Environments.** The nearest folder at or above the `.http` file holding `http-client.env.json` or one of its
  override files. Layering: `$shared` from the main, `.private` then `.user` file, then the named environment from the
  same files in the same order. File variables beat the environment; `HttpFileRunOptions.Variables` beats both.
  `$dotenv` reads the nearest `.env` defining the name, from the `.http` file's folder up to the nearest folder with a
  project file.
- **Redaction.** Every value that came from a secret, `$processEnv`, `$env`, `$dotenv` or a `.user`/`.private`
  environment file is recorded with the reference that produced it (`{{$processEnv API_KEY}}`, `{{ApiKey}}`,
  `{{$secret Name}}`), and its URL-escaped form too. `Redact` replaces the longest value first, so a value containing
  another is not half-replaced. Failure messages are redacted when created; exchanges keep the raw wire data and
  `Redact(exchange)` gives a redacted copy (URI, headers, and bodies that are UTF-8 text). Values shorter than 4
  characters fail the run: replacing them everywhere would mangle unrelated text. `ToString` on a recorded value and
  on an environment value never prints the value.
- **Determinism.** Time comes from `HttpFileRunOptions.TimeProvider` and randomness from `HttpFileRunOptions.Random`.
  `$guid` is built from the `Random`'s bytes with the version 4 bits set, so a seeded run repeats.

## HTTP

`Nullean.Snapshots.Http` snapshots HTTP responses and runs `.http` files with `Nullean.HttpFileParser`;
`.Http.Assertions` holds the AwesomeAssertions extensions, apart from it, so the AOT CLI references the runner without
AwesomeAssertions (as `.Browser` and `.Browser.Assertions` are split).

- **One format, `.responses`, named "HTTP",** for a single response and for a file's run: a section per response,
  `## {heading}`, `status: {code} {reason}`, the chosen headers, a blank line and the body. A file's heading is the
  request as written (`login: POST {{host}}/api/login`), variables unresolved, so hosts and secrets never reach it and a
  host change renames nothing; a single response's is its method, path and query, or `response` with no request.
- **Headers are an allow-list:** `content-type` and `location`, plus what `Headers` names, lower case, sorted, several
  values joined with `, `. Dates, request ids and server names change between runs, so writing every header would
  make every snapshot need scrubbers. `authorization`, `cookie`, `set-cookie` and `proxy-authorization` are never
  written, even when named: they carry credentials, and a snapshot is committed.
- **Bodies are decoded first** (the runner decodes, and `RenderAsync` undoes gzip, deflate and br a handler left in
  place), so compression never shows; `content-encoding` is written only when chosen. An encoding it cannot undo makes
  the body binary.
- **Three kinds of body, by media type.** JSON (`application/json`, `+json`) through `JsonTree.Pretty`, written raw:
  its lines start with whitespace, a bracket, a quote or a scalar, never `## `. Text (`text/*`, XML, JavaScript,
  YAML, other JSON types such as NDJSON, form posts, anything with a charset) quoted with `> ` on every line, as journey
  reads are, so a body can never start a section. Anything else is `binary: {n} bytes, {media type}`: bytes in a
  committed text file help nobody. Invalid JSON with a JSON type is text, so it can still be read.
- **Parsed into `[{request, status, headers, body | text | binary}]`,** empty parts left out. The three body kinds are
  different keys rather than three shapes under `body`, so a JSON string and the same text are not equal. The header
  map compares in any order; a JSON body's spans are moved to its lines in the whole file. Compared by TreeDiffer, then
  the line diff, as journeys are.
- **Redacted twice.** Each exchange goes through `HttpFileRunResult.Redact(exchange)` before rendering, as the parser
  intends, and the rendered text goes through `Redact(text)` again: pretty-printing unescapes JSON strings, so a value a
  server echoed as `\u002B…` (System.Text.Json escapes `+`, common in tokens) reads as the value only after rendering.
  The failure message is redacted too.
- **A request that stops the run fails the assertion** even when the partial transcript matches, with `Request
  stopped at {file}:{line}: {request}` and the message first, as a failed journey step does. Error statuses are
  responses.
- **`.http` files are keyed by `Snapshot.MatchFile`**, so a test and `snap http run` share
  `.snapshots/{dir}/{name}.verified.responses`. `[HttpFiles(folder = "http")]` is `[SnapshotFiles(folder, "*.http")]`.
  A single response (`MatchHttpSnapshot`) is keyed by the test, like any snapshot.
- **`snap http run`** is `snap journey run`'s shape: the runner's own client (the parser's, which follows redirects
  itself, keeps a cookie jar and decompresses), never accepts, never writes the manifest, globs over `*.http` skipping
  `bin`, `obj`, `node_modules` and dot folders. `--env`, `--var name=value` and `--header` match the test options.
  Exit codes: 0, 1 differs or a request failed, 2 usage or parse errors, 3 when a `.http` file, environment file or
  user secrets file cannot be read (an `IOException` or `UnauthorizedAccessException`); unlike Chrome failing to
  start, that is per file, so the other files still run. It adds no trim or AOT warnings to the published tool.
- **Tests run a real server**: an `HttpListener` on a free port (as the parser's tests do) and, once, ASP.NET Core's
  in-memory `TestServer` (`Microsoft.AspNetCore.TestHost` 10.0.0, test-only) for the `WebApplicationFactory` path.

## Inline snapshots

`MatchInlineSnapshot` (and `MatchInlineJsonSnapshot`, `MatchInlineYamlSnapshot`, `MatchInlineHtmlSnapshot`) keep the
expected value as a string literal in the test; accepting rewrites that literal. Text, JSON, YAML and HTML only: an
image or a transcript is not something to read in a source file.

- **Finding the literal needs no Roslyn.** The compiler fills in `[CallerLineNumber]` and
  `[CallerArgumentExpression(nameof(expected))]`; the source text of the argument says which of a call's arguments is the
  literal (a named `expected:`, the second argument of the format overload, one of two calls on a line), and the method
  name and line say which call. The line is the one of the `.MatchInlineSnapshot(` name for a chain over several lines
  (checked against the real compiler, with a test that reads its own source), and the finder also accepts any line of
  the call or its statement. A small C# lexer (comments, characters, regular, verbatim, interpolated and raw strings)
  does the rest, because `snap` is a native AOT tool and Roslyn would be megabytes. Roslyn is a test-only oracle
  (`Microsoft.CodeAnalysis.CSharp`): a property test checks that what the rewriter writes parses to the same value, and
  that our reader agrees with Roslyn on literals it did not write.
- **Wrappers must be called directly from the test**, with a parameter named `expected`: the finder searches the source
  for the wrapper's method name (`InlineSnapshotCallSite.MethodName`). A helper that forwards to `MatchInlineSnapshot`
  would put the line of the helper, not the test, in the record.
- **No verified file; a received record.** A failing inline snapshot writes `{key}.L{line}.received.inline`, JSON with
  the format, method, test file (relative to the received folder, as the marker's `verified=` is), line, the argument's
  text, the value the literal held (null when left out) and the value to write. It sits in the received tree, so discovery,
  `reject`, the `.tmp` rule and `snap status` need nothing new; `PendingSnapshot.VerifiedPath` is the test file, which is
  where accepting writes. The key is `{Project}/{dir}/{Class}/{Method}.L{line}[.{argsHash}]`: the line tells two calls in
  one test apart without a name, which a literal in the source could not carry. The project still gets a run manifest
  (with no entries), so a project of only inline snapshots does not read as "no manifest" in `snap orphans`.
- **The expected literal is not scrubbed, the actual value is.** As for a verified file. The literal is compared
  normalised (line endings, one trailing newline), so `"a"` and `"a\n"` are the same snapshot.
- **What is refused, with the reason, leaving the snapshot pending:** an expected value that is not a plain literal
  (interpolated, constant, concatenation, variable); a literal that no longer holds the value the test ran with; test
  cases of a data-driven test that disagree about one literal (all of them, since none is more right); a test file
  outside the project (library) or `--root` (CLI), or one that is not `.cs`. Cases that agree are fine.
- **A hash of the test file is in the record.** Accepting one literal can move the lines of the next (one line becomes
  five), and a later record would then locate its call by a stale line; with a repeated literal text it could land on
  the wrong call. So an accept is refused when the file's hash differs from the one the test saw ("run the tests
  again"), and everything pending for one file is applied in one rewrite from the original text, bottom-up, so the
  edits cannot disturb each other. `snap review` collects its accepts and applies them together when the walk ends.
  Without a hash (the test could not read its source) the located call, the argument text and the old value still must
  agree.
- **`SNAPSHOT_ACCEPT=1` edits at process exit,** not during the test: the literal is located and checked at the
  assertion (so a literal that cannot be rewritten fails at once with the reason, and the record is written), the edit is
  queued, and `ProcessExit` applies them, with the manifests, one write per file, atomically, keeping the file's line
  endings and byte order mark. A failure to apply writes the records back and says so on stderr. The test host may be
  running the assembly built from the old text meanwhile; that is fine, it is already loaded.
- **The literal:** a regular literal with C# escapes when the value is one line; otherwise a raw `"""` literal indented
  one level (a tab in a tab-indented file, else four spaces) past the line that holds the call, with as many quotes as
  the value's longest run of quotes needs plus one, at least three. A multi-line value with control characters, a
  separator Roslyn treats as a line break (U+0085, U+2028, U+2029) or a lone surrogate is written as a regular literal
  with escapes, because a raw literal would not read back as the same text.
- **Known limit:** a tree format reports a changed value by its position in the verified file (`(verified.json:14:5)`).
  Inline, that position is a line and column in the expected text, which the message still calls `verified.json`.
  Relabelling it needs a name on `SnapshotFormat.Compare`; not done here.

## Transcript modes and variants

- **`TranscriptMode.Off` keeps the run's own assertions and drops the comparison.** A live site or service returns text
  that drifts, so a journey or `.http` file against one fails on content nobody changed. `Off` runs everything and fails
  only when a step or request fails, an `expect` line included. It writes no received file and claims no key, so no
  verified file exists to go stale or look orphaned. It lives in core (`Nullean.Snapshots`) because the journey and
  `.http` packages share it.
- **A variant is the snapshot's `name`.** `MatchFile(..., variant)` puts it where a test's `name` goes in the key
  (`journeys/shop.preview`), so the verified file is `shop.preview.verified.journey`, the received file, the run
  manifest line and `snap accept <key>` all follow the existing rules and `snap orphans` needs no special case.
  Variants use the same name check as `name` (letters, digits, `.`, `-`, `_`, no leading or trailing dot).
- **A variant never falls back to the plain file.** A variant with no verified file of its own is a new snapshot, as
  any other missing verified file is. A fallback would let a flag-on run pass against flag-off output.

## HTTP expectations and read-only runs

- **An unmet `@expect` is a failed request, not a snapshot difference.** The runner checks it after the response and
  stops the run with the same failure a refused connection gives, so it fails the test in both transcript modes, names
  the request first, and the response is already in the transcript. Putting it in the snapshot would make `Off` mode,
  which exists for live services, unable to assert anything.
- **Three kinds, no scripting:** `status`, `header ~` and `json`. They cover a live check without a script language
  (JetBrains response handlers are refused for that reason). `equals` over several selected values means every one,
  `contains` means one, so a wildcard path reads as "all of them are" and "one of them has".
- **JSONPath wildcards only for expectations.** `{{login.response.body.$...}}` still takes a single value; `[*]` and
  `.*` select several, which a variable cannot hold.
- **Read-only is decided by the method, with `# @readonly` as the way out.** A run against production must not depend on
  each author remembering to mark writes, so everything that is not GET, HEAD or OPTIONS is refused before anything is
  sent. A JSON-RPC call over POST that only reads (MCP `tools/list`) says so on the request, where a reader sees it.

- **Negation is a prefix of the operator, `matches` is a regular expression.** `not` goes before `equals`, `contains`,
  `matches`, `~` and a status (`json $.a not contains x`), so the positive grammar and its messages stay as they were. A
  negative holds when nothing is there to have it: a JSONPath that selects nothing, a header that is absent. A leak check
  must not fail because the field it guards is not in the response. A positive `json` still fails on no selection.
  Regular expressions are .NET's, culture invariant, with a two second timeout; a timeout counts as no match.
  `body` is new for what no path reaches (a stack trace in an HTML error page).
- **`@known-fault` is a marker on the request, not a kind of expectation.** It keeps the request run and in the
  transcript, so a fault documented this way is still compared like any other response. Unmet expectations are reported on
  `HttpFileRunResult.KnownFaults` and `HttpTranscript.KnownFaults` and never fail the run; the test framework has no
  third outcome, so showing them is up to the caller (`snap http run` prints `known fault` lines). When every `@expect`
  holds, the run fails at the marker: the fix has shipped, and a marker that stays would hide the next regression of the
  same request. It needs an issue text and an `@expect`, since a marker with nothing to miss could never be wrong. It
  says nothing about the transcript: a fixed server also changes the response, so the verified file still needs its own
  update.
- **`@known-fault` on an `@each` request is judged per case.** Each case is its own check: a case that misses its `@expect` is a
  known fault with the case's label (`HttpFileKnownFault.Case`), and a case that meets every `@expect` fails the run with the marker
  named wrong for that case. The alternative, a marker that is wrong only when every case holds, would let a fixed case hide
  behind faulty ones and needs the run to defer the verdict until the last case; a matrix with mixed cases is split into requests.
  The oracle still runs on a known-fault exchange, after the expectations. `@continue-on-failure` applies to the wrong-marker
  failure like any other failure. CI reports follow it: every case of the matrix is its own skipped JUnit case (`known fault: <issue>`) with its own
  `::warning` at the directive's line, so a fixed case is a failed case and not a hidden one (pinned by `HttpCliReportTests`).
- **`@expect transport refused` is satisfied by `ConnectionError`, `SecureConnectionError` and `ResponseEnded`.** A
  refused or reset connection, a failed TLS handshake and a server that closes the connection without answering (what
  plaintext on a TLS port often looks like). A name that does not resolve and a timeout are not: a typo in the host must
  not pass as a security check. It stands alone on its request (a parse error otherwise) and the request has no exchange,
  so it has no transcript section and a later `{{name.response...}}` reference to it cannot resolve. The alternative pass
  from the issue, a redirect to a matching target, is not built: it is `@no-redirect` with `@expect status 3xx` and a
  `header location ~`.

## HTTP load

- **Open loop, shed not queue.** Arrivals come every `1 / rps` on the injected clock, whatever the server does. One that
  finds `concurrency` runs in flight is recorded as shed and dropped. A queue (or a bounded worker pool, which is one)
  would hide an overloaded server by lowering the offered rate; shedding keeps the rate honest and makes overload a
  number. Arrivals behind schedule fire at once and are never skipped to catch up.
- **An arrival is one whole file.** A file's requests chain (a login feeds the next request), so the unit of load is the
  file, and `--rps` counts file runs. Requests are the unit of results and percentiles. Several files are round-robin
  by arrival; weighted mixes are not done (list a file twice for a 2:1 mix).
- **One shared client, no cookies.** The runner creates (and disposes) a client per run when given none, which for load
  would open new connections every arrival. All arrivals share one, so connections are reused; a shared cookie jar would
  make them one user, so none is kept. A flow that needs `Set-Cookie` between requests is not supported under load.
- **Per-request time lives on `HttpFileExchange.Elapsed`** (wall clock, set by the runner, outside every snapshot), so
  load reuses the runner and snapshots are untouched. A request that failed with no response has no exchange; its time is
  the run's time beyond the completed requests.
- **Not a snapshot.** Timings are unstable, so nothing is compared or written under `.snapshots`. The result is for
  thresholds in a test or a report; `--results` writes JSON lines for other tools.
- **Exit code 1 only for failed requests.** Error statuses and shed arrivals are what a load run measures; a threshold
  on them belongs to the caller (the library result, or reading `--results`). Not done: `--fail-on-shed`, ramping rates,
  think time, warm-up exclusion.
- **Generated cases and continued failures are requests of their own.** An `@each` case (#133) is one request row headed with its
  label, and a run with several failures (`@continue-on-failure`, #128) gets a failed row per failure: the row of the exchange when
  there was one (an unmet `@expect` or an oracle reason), else a row with no status. Time beyond the completed requests is charged
  to the first failure without an exchange, the others count zero. The run's `Oracle` and `Scope` (#127) apply to every arrival,
  because the load run is built from the same `HttpFileSnapshotOptions`.
- **Tests inject the clock.** The scheduler takes a `TimeProvider` and an executor, so shedding, pacing and rotation are
  tested exactly with a clock the test advances; real runs against the test server assert counts and statuses only.

## Journeys that apply to some sites

- **The library reports, the test skips.** `JourneyTest.Unmet` and `SkipReason` return a reason; the core package has no
  test framework, so the skip itself is one line in the test (`Skip.Test(why)` in TUnit). A run that quietly passed a
  journey it did not run would look the same as one that ran it.
- **A skip is decided at run time.** The flags of a site are known only once its host is up, after TUnit has discovered
  the tests, so discovery cannot skip a journey. It can name them (tags), not decide.
- **`SkipReason` also reads `@mutates`.** A read-only run is the one place the header and the options meet. The guard in
  the browser still refuses the write if the header was forgotten.

## Header directives in .http files

- **Same grammar, separate parser.** `Nullean.HttpFileParser` stands alone (no dependencies, AOT and trim clean), so it
  carries its own copy of the header grammar of Nullean.Cdp's journeys instead of referencing it. A conformance test in
  the browser tests parses the same text with both and compares metadata and error messages, so the copies cannot drift.
- **Unknown `@` words stay comments in `.http` files.** A journey rejects `@requries`, because a typo there turns a
  condition off. In a `.http` file `@note`, `@no-log` and `@connection-timeout` are other dialects' directives and
  have always been plain comments here, so only the five header names are recognised, and a typo of one of them
  (`@require`) is not caught. Checking against the five names would reject other tools' files.
- **The header is the first block.** A directive after the first `###`, or after a request, is an error naming the
  header, so a `@requires` in the middle of a file cannot silently apply to nothing.

## Tags as TUnit categories

- **Tags are categories, a skip is not.** TUnit attaches categories when a data source yields a case (`TestDataRow`), so
  `@tags` can drive `--treenode-filter`. A case cannot be skipped there: whether `@requires` holds depends on the site's
  flags, known only after the host is up, so the skip stays a run-time decision (`Unmet`, `SkipReason`).
- **The header is read without a parser.** The TUnit package depends on neither Nullean.Cdp nor Nullean.HttpFileParser,
  and a malformed directive must not break test discovery. `SnapshotFile.Tags` reads the `# @tags` lines before the first
  step or request and leaves out names that are not valid; the parsers report them when the file runs.
- **Display names are set explicitly.** A `TestDataRow` shows its data expression (`Run(file)`) unless given a display
  name, so the data source writes `Run(<name>)` itself, as the arguments used to render.

## The console runner

- **One runner for every tool that prints a run.** `snap journey run` printed `ok <key>` and raw messages, ran one journey at a
  time, and ignored `@requires` and `@mutates`; docs-builder's `docs-journeys` had the better output but kept it to itself.
  `Nullean.Snapshots.Browser.Console` holds the runner and the reporter, so the CLI and other tools print the same thing.
  It is a library with no `Process` use: a tool that wraps it calls it in process.
- **The caller finds journeys and decides what compares.** The runner takes the files with the ids they go by, and a `Compare`
  function. It has no globbing and no knowledge of verified files, so `snap` keeps its engine and its glob rules, and a tool that
  only checks `expect` lines passes no `Compare`.
- **The runner does not learn about sites.** Features, build type and env are inputs. Reading them from a page (docs-builder's
  `docs:*` tags) is the wrapper's job, because the tag names are the site's.
- **A step failure and a differing transcript are shown differently.** A failing step shows the step and the error. The partial
  transcript is still compared, as in a test, so a received file is written for review, but its diff is left out of the output.
  A transcript that differs after every step passed shows the comparison's own message as written, never reflowed.
- **The exit code for a journey that cannot be parsed is an option.** `snap` documents 2 for it and docs-builder documents 1.

## GitHub Actions reporting

- **Annotations for failures only, capped.** An annotation shows on the pull request at the journey's failing line. A skip is
  not a problem to fix, so it is one line in the summary and nothing else. GitHub shows ten error annotations per step, so the
  eleventh failure becomes one warning that counts the rest.
- **Detail depends on the size of the run.** A short run lists every journey in the summary and leaves failures expanded in the
  log; a long run lists only the failures in the summary and folds each failure into a log group, because a run with many
  journeys is read for what broke. Groups are collapsed by GitHub, so the annotation carries the error for those.
- **On by detection, off by an option.** `GITHUB_ACTIONS` turns it on, and the tests clear it, so the output of the other
  tests does not change in CI.

## One reporting implementation

- **Internal types in core, not a package.** JUnit XML, annotations, log groups and the step summary live in `Nullean.Snapshots/Reporting`
  (`CheckResult`, `JUnitReport`, `GitHubActionsReport`) and reach `Nullean.Snapshots.Browser.Console` and `snap` through
  `InternalsVisibleTo`, the way the CLI already reaches core. The journey runner could not be the home: it drags in Nullean.Cdp, and
  `snap http` and `snap process` must not. A new package would be a public API for something only our own tools use. Core
  stays dependency-free (`XmlWriter` is part of the BCL and was already AOT-compiled with the runner).
- **The model carries the words each report needs, not a journey.** A `CheckResult` has a class name and a name, a status, a time, and
  a `CheckProblem` with the JUnit message and text, the plain message, the failing command and line, and the facts (page, screenshot).
  The journey adapter in Browser.Console fills it from a `JourneyOutcome` and keeps the journey strings ("journey did not run",
  "transcript differs", `Page:`, `Screenshot:`), so the journey output is unchanged byte for byte.
- **`ClassName` and `Name` are explicit.** Journeys split their id on the last `/`, which is right for a path and wrong for the name of
  a request, which can be a URL. Each source decides its own split.
- **JUnit is rendered to a string and written separately** through `IFileSystem` (UTF-8, no byte order mark, the folder created), so a CLI
  test checks the report on a mock file system. Journeys still write on the real one and still throw when they cannot, as before.
- **The workspace is a parameter.** The annotation path takes the workspace as an argument, so a test can inject it; the journey code
  still reads `GITHUB_WORKSPACE` itself.

- **`snap http run` reports a case per request, and per `@each` case.** A JUnit case needs its own time and verdict, and an
  `@each` run of a hundred cases with one failure is one failed case, not one failed file. The case is named after the request's
  heading (with its `[name=value]` label) and grouped by the file's path without `.http`; the heading can hold a URL and slashes,
  which is why the id is not split. The detail the CLI needs (per exchange time, failure and `@known-fault` line) travels on an
  internal `HttpTranscript.Detail`, so the public transcript is unchanged.
- **A known fault is `skipped` with a warning.** It is a request whose `@expect` is known not to hold, so it is neither a pass nor a
  failure: JUnit says `skipped` with the reference, and a GitHub Actions run gets a `::warning` at the `@known-fault` line. A flaky
  journey and a known fault are both "warning" to the shared code.
- **A request never reached is `skipped`, not absent.** The run stops at the first failure unless `@continue-on-failure`, so the
  requests after it show as `not run: stopped at line N` and a report always has every request of the file. The cases of an
  `@each` request that were never reached are not listed: only the label of a case that ran is known.
- **A transcript that differs is a case of its own, unless a request failed.** A failed request is the finding; the partial
  transcript differs from the verified one anyway and would be a second failure for the same cause. Journeys already work this way.
- **Parse errors are one failed case per error, at the error's own file and line**, so an error in an environment file is
  annotated on that file. A file that cannot be read is a failed `run` case.
- **A JUnit file that cannot be written is exit 3 on the new commands.** The workflow expects the artifact, so a missing one is an
  error, but it is not a usage error and the run's own result is still printed. Journeys keep what they do: the exception reaches
  the caller. Reporting changes no other exit code.
- **`snap http compare` is one case per file, and a stale rule is a warning at the rule.** A comparison has no per-request verdicts,
  so the file's `compare` case is failed with the failure message. A stale rule is fixed in the `.differences` file, so the
  warning carries the rule's own file and line. It is skipped when the run pruned, since the rules are then being rewritten.
  The line of a request that failed inside a comparison is not carried: the message names it, and a compare is a file-level finding.
- **`snap http load` is one case per file and request, and what it measures is not a verdict.** The case time is the total of its
  requests and it fails when any failed, at the line of the first failure. Shed arrivals and error statuses are what the run
  measures, so they appear in the step summary (the rendered load figures, as a text block) and in no case.
- **`snap process run` is one case named by the snapshot's key**, at the `--snapshot` file. The result is redacted before it is
  rendered, and the report is built from the compared snapshot only, so a secret that never reaches the snapshot cannot reach
  JUnit, an annotation or the summary; a test runs the real runner to pin that.
- **`--github-actions` is one switch for annotations and the step summary**, `--no-github-actions` turns both off, and without it
  `GITHUB_ACTIONS=true` decides. It is read from the variables the CLI is given, not the process's, so a test sets them and the
  real environment cannot leak in. On `snap journey run` and `compare` the default is what it was; only an explicit switch changes it.
- **Annotations name the file relative to `GITHUB_WORKSPACE`.** The `.http` path shown in the output is relative to `--root`, which
  is not always the repository root, so the annotation uses the full path and makes it workspace-relative. Outside the workspace, or
  with no workspace set, the annotation has no file rather than a wrong one.

## Retries

- **Off by default, per journey.** `Retries` (`--retries`) reruns only the journey that failed, in the same Chrome and in the
  slot it already holds, so a run against a live site survives one stalled navigation without repeating the journeys that passed.
- **A flake is reported, never hidden.** A journey that passes after a failure passes the run, but it prints `flaky` instead of
  `ok`, counts as `(n flaky)` in the totals, shows what every failed attempt stopped at, is a warning annotation and a
  summary section on GitHub Actions, and is a `flakyFailure` in the JUnit report (`rerunFailure` when it never passed), as
  Surefire writes them. A journey that fails every attempt reports its last failure and carries the earlier ones.
- **What is not retried:** a source with errors, Chrome failing to start, and a finished transcript that differs from the
  verified one. Those are findings, not timing; a step that failed or threw is what a retry can fix.
- `IJourneyReporter.Retrying` has an empty default, so a reporter written before it still compiles.

## Preconditions

- **A run waits for the site before it starts.** `JourneyRunOptions.Preconditions` (`--wait-for`) are waited for one after the other
  in the shared Chrome, after it started and before any journey is planned to run, with Nullean.Cdp's
  `JourneyPreconditions`. A site that shows the old build, or whose cache has not cleared, then fails the run once and says so,
  instead of failing every journey or looking like a flake.
- **Its own exit code, `Precondition` (4).** It is neither a failed journey (1) nor a usage error (2), so a workflow can tell "the deploy
  is not live" from "the site is wrong". Nothing runs, `--retries` does not apply, and the run still reports: the reason on
  stderr, a failed `preconditions/wait` case in JUnit and the step summary, and an error annotation on GitHub Actions.
- **They come before the journeys are planned.** A deploy that has just landed can change the flags and the build type that `@requires`
  and `feature` blocks are judged against, so `JourneyRunOptions.RefreshAfterPreconditions` lets the caller read them again once the
  wait is met, and the plan, the skips and the run use the refreshed options. The wait therefore also happens when every journey
  would be skipped; Chrome starts for it.
- **The flags are parsed here, once.** `JourneyWait.Parse` (`JourneyWaitFlags` in, `JourneyWaitParse` out) is what `snap journey run`
  and any tool on `JourneyConsoleRunner` call, so the syntax cannot drift between them. `==`, `=~` and `=*` are found outside quotes
  and brackets, and the last `@` outside them starts the attribute: `a[href='mailto:docs@elastic.co']==Contact` is a selector
  with no attribute. A problem is plain text naming the flag; the caller adds its own prefix.
- **`--wait-for` is `target==value`, not `target=value`.** A CSS selector may hold `=`, `~=` and `*=` (`meta[name='docs:build']`,
  `a[href*='x']`), and quoted text may hold anything, so `==`, `=~` and `=*` outside quotes and brackets are the operators. `header:` marks a
  response header, `@attribute` an attribute, and no `@` means the element's text.
- **`compare` waits for the target only.** The baseline is another release, so the value that proves the target deployed is
  not the baseline's.
- `IJourneyReporter.Waiting` and `Waited` have empty defaults, so a reporter written before them still compiles.

## Failure screenshots

- **Off unless asked for.** A screenshot can show private data, so `ScreenshotOnFailure` and `--screenshot-on-failure` are opt-in,
  as in Nullean.Cdp. A failure always names the page it stopped on.
- **Drawn with Nullean.TerminalImages, only on a terminal.** The console reporter draws the image under the error with the best
  protocol the terminal has, and draws nothing in CI, in a pipe, or when detection says the terminal cannot show images. A
  failure to draw never fails a run. The file is written by Nullean.Cdp into the journey's artifacts folder.

## `snap journey run` and usage text

- **Words that look like options are one error, not one per word.** `[--variant plain]` copied from usage text reaches the
  command as the files `[--variant` and `plain]`, and each used to print `no journey matches`. A word that starts with `-`
  or `[-`, or ends with `]` without a `[`, and matches no file, is reported together with the command it spells without
  the brackets. A real glob keeps its own error, and a journey whose name starts with `-` still runs when the file exists.
- **`snap journey run` is the first user of the runner and changes its output.** A passing journey prints `ok      <path> (time)`
  where it printed `ok   <key>`, and every run ends with the totals. It now honours `@requires` and `@mutates`, runs four
  journeys at a time, and a run where every journey was skipped exits with 1 unless `--allow-all-skipped`. The ids are paths
  relative to the root, because a journey of a `snap` run is a file, not a snapshot key; the failure message still names the key.

## Expected differences

Rules, in a checked-in `*.differences` file, for what may differ between two runs of one journey or `.http` file against
two sites. This change is the rules and what reads them; running the two sites is a separate one.

- **A rule says what changed, in the transcript's own terms.** `added`, `removed`, `changed`, `ignore`, then a target the format
  reads: an accessibility selector or `url`/`text` for journeys, `status`, `header`, `body PATH` for `.http`. The core owns the
  grammar, sections, includes, matching of verbs to difference kinds, staleness, suggestion, record and prune; a format owns what
  a target means (`RuleTargets`, one `IRuleTarget` per rule). Sections are the transcript's top-level items, headed by `step` or
  `request`, so a rule's `## heading` is a glob over that.
- **The sidecar, and a `.differences` file in each folder on the way.** `shop.differences` next to `shop.journey` is the file's own; a hidden
  `.differences` in any folder from the file's up to the git root applies to every file below it, root first and nearest last, and the sidecar
  after them. Any journey can then be compared without a line in it, and a folder shares what its journeys share. A folder file's rules are
  shared (see below), so they never go stale per file. The file is hidden, so the scoped file system allows that one name.
- **A rule that matches nothing is stale, and stale fails, except `maybe` and shared rules.** The run reports what is gone so an
  excuse does not outlive the difference. A rule from an `include` or a folder file is shared by many files and cannot be judged by one of them;
  rules in the sidecar and in `include?` files can.
- **Ephemeral differences have their own file.** `include?` may be absent, so the differences of one preview live in a file that
  can be checked in on the pull request that needs them, deleted at release, or never checked in. Promoting a difference is moving
  its line. `Record` writes only to a declared `include?` of the run (anything else is an error: a file nothing reads would make
  the next run pass for no reason), and `Prune` removes only stale rules of such a file.
- **Everything is read through `Nullean.ScopedFileSystem`, scoped to the git root.** An include cannot leave the repository and a
  symbolic link is refused, both as errors that name the include line; `include?` means "may be missing", not "may be outside".
  The scoped file system answers `false` for a file it refuses rather than throwing, so the loader checks the path is under the
  root first and asks the unscoped file system whether a "missing" file is really there. `//path` is the git root (found by the
  `.git` walk-up); a plain path is relative to the including file. An include path is read as text, not tokens, so `//` is not a
  regular expression.
- **A suggestion is the most general rule that is honest.** An index in a body path becomes `[*]` (the next run's array has other
  lengths), a changed text over 80 characters or with a newline carries no values and a comment instead, and a changed node is
  named by its role, with the old and new values after it. `added heading` does not excuse an attribute appearing on a heading;
  that needs `added heading [selected]`.
- **A renamed node matches by its old or its new name.** A rule for `link "What*"` must find the link whether the difference
  was found against the baseline's name or the target's.
- **Tested** with a CsCheck property per format (the suggested rule for every difference of two random trees explains that
  difference and leaves nothing stale), and by mutating the engine (sections ignored, shared rules going stale, `maybe`
  ignored, the repository scope check removed), each failing tests.

## Shape mode

- **A projection of the transcript, not a comparison option.** `TranscriptMode.Shape` (and `HttpSnapshotOptions.Shape`) changes
  what is written, so the verified file is itself the shape and the existing `HttpSnapshotFormat` compares it unchanged. An
  option on the differ would have kept values in the verified file, where a diff of them is noise a reviewer has to read past,
  and would have needed a second way to say "these two trees are equal". The run's transcript has `Mode = Compare`.
- **`TreeShape` lives in core** (`Trees/TreeShape.cs`) beside `Node`: it is a function on trees, and the site compare will
  project journey and `.http` trees with it. Strings become `"string"`, booleans `false`, integers `1`, floats `1.0`, `null`
  stays; keys are sorted, so the order a server happened to write them in never shows.
- **An array collapses to its distinct shapes.** One entry per scalar kind, one merged map for the maps, one merged array for the
  arrays. Item counts never show; which properties any item had does. `null` is absorbed by a value of another kind
  (a nullable field), because keeping both would make a field that is sometimes null a different shape on every run.
  Maps whose shared keys disagree about kind stay separate entries rather than lose a kind; which entry such an item joins
  depends on item order, and only in that case. An empty array stays `[]`.
- **Text is not shape.** A text body is written `text: {media type}` and parses as `text-type`, a key of its own, so a JSON
  string and the same text are still different things, as in a plain transcript.
- **Journeys reject it.** `JourneySnapshot.RunAsync` throws for `TranscriptMode.Shape`: an accessibility tree's names and
  text are its content, and reducing them to kinds would leave nothing. Differences that are expected between two sites
  are expressed as rules instead.
- Tested by CsCheck properties (idempotent; changing values but not kinds changes nothing; key order changes nothing; one
  added root property is exactly one difference), and by mutating the projection (no map merge, strings keeping their value),
  which fails them.

## Comparing two sites

- **The baseline is a received-tree file, not a snapshot.** `{name}.baseline.{ext}` and, when a comparison fails, `{name}.target.{ext}` sit
  next to where a received snapshot would. Neither holds `.received.`, so discovery, `snap status`, `review` and `reject` never see them
  (a test pins it), they claim no key and write no manifest line, and `snap orphans` has nothing to say about them. Re-running the
  target against a kept baseline is `--reuse-baseline`: the baseline site is only run for files that have none.
- **The CLI runs two passes of the console runner, not a new runner.** Pass one runs the baseline site and its compare function seeds the
  transcript; pass two runs the target and its compare function is the comparison. `@requires`, `@mutates`, read-only runs, parallelism,
  JUnit and the step summary all come from the runner. Pass one reports to a buffer that is only shown when it did not finish (a baseline
  that stopped at a step is never seeded: a partial baseline would excuse nothing and report everything), always allows an all-skipped
  run (pass two decides that), and writes no JUnit or step summary. A journey is skipped the same way in both, since `@requires` is judged
  against one set of flags, not against each site.
- **Shape is the default for `.http` compare, values on request.** Two sites rarely agree on values; the properties are the point. Each side's
  origin is replaced by `{origin}` (`HttpFileSnapshotOptions.BaseUrl`), because a `location` header or a body that links to itself would
  differ on every run. Journeys already scrubbed their base URL; the transcripts are never shaped, since an accessibility tree's text is its content.
- **Each site's URL is a variable, `host` by default.** `.http` files already write `{{host}}`, and the transcript headings keep it
  unresolved, so a heading is the same on both sites. A `/`-relative URL needs a client with a base address, which the runner's own
  client does not have; compare is for files that use the variable.
- **`--record` and `--prune` take the file explicitly.** Recording is the only thing that writes outside the received tree, so it is named
  on the command line, must be an `include?` of the run's rules, and writes nothing else (see "Expected differences"). A recorded difference
  does not fail the run: the agent's loop is compare, record, read the lines, compare again.
- **A suggestion is printed with every failure.** The `Rules that would explain them` block is the rule lines under their headings, so a
  person can paste them into a rules file and an agent can paste them into the `include?` file, without a flag.
- **Library and CLI share one orchestration for `.http`** (`HttpFileSnapshot.CompareCoreAsync` with a `SiteStore`), differing only in where
  the baseline lives: the library's engine for a test, the CLI's own for `snap`. A journey's library compare runs the two sites in order;
  the CLI's goes through the runner so it is not a second runner.
- **Tested** with the CLI on a mock file system and a fake browser or server, with two real HTTP servers (one a "preview" with an extra
  property and other values) and with Chrome on two folders of pages, and by mutating the origin scrub and the removal of a stale target file.

## Screenshots in a comparison

- **The journey takes them; the comparison compares them.** A journey's own `screenshot` step writes PNGs, which Nullean.Cdp already does,
  so a comparison needs no new capability and no end-of-run hook: what to photograph and how (`--full`, an element) is the journey's
  call, and a journey without such a step has nothing to compare. A step failure's screenshot (`--screenshot-on-failure`) is separate and
  is passed through.
- **A folder per site.** `{name}.baseline.artifacts` and `{name}.target.artifacts` in the received tree, because a run empties its artifacts
  folder first and the second run would otherwise erase the first's pictures. A reused baseline's folder is left alone, so
  `--reuse-baseline` still has pictures to compare. With `--artifacts` the two sites write to subfolders of the folder given, which every
  journey shares, so pairs cannot be told apart and nothing is compared.
- **Pairs by name; the comparison is image snapshots'.** `SiteImages` pairs the PNGs of the two folders by their path in them and compares
  each pair with `ImageSnapshotFormat` (pixelmatch's perceptual distance, anti-aliasing left out), so a screenshot of two sites is
  compared the way a screenshot snapshot is. A different size, a picture only one side took and a PNG that does not decode are differences
  too. The diff image is `{name}.diff.png` next to the target's picture and never counts as a screenshot on a later run.
- **A differing screenshot is reported, not a failure, unless asked.** A page that says something else looks different, so on a live site
  a pixel difference is expected and the transcript rules are what judge a run; `--image-diff fail` is for pages that should be identical,
  and `off` skips the comparison. The report is printed after the run rather than between journeys, so the status line is not disturbed
  and the diff can be drawn where the terminal supports it (`TerminalPicture`, the reporter's drawing, now shared).
- **`Nullean.Snapshots.Images` is split from its assertions**, as `.Browser`/`.Browser.Assertions` and `.Http`/`.Http.Assertions` are:
  `MatchImageSnapshot` moved to `Nullean.Snapshots.Images.Assertions` (same namespace, so only the package reference changes). The format,
  the PNG codec and the comparison stay in `Images`, which no longer carries AwesomeAssertions, so `Nullean.Snapshots.Browser` and the
  native `snap` tool can reference it. Both are pre-1.0.
- **Each changed place is boxed in blue, opt in.** `ImageSnapshotOptions.OutlineRegions` draws a two-pixel rectangle three pixels outside each of the
  regions the comparison already finds (touching 8x8 cells, so a changed word is one box), at most 100. It is off by default so existing image
  snapshots' diff images do not change, and on for a site comparison, whose pages differ in a few places among many that do not. Blue, because the
  diff image already uses red for a difference and yellow for anti-aliasing. The boxes change nothing but the picture: the summary, regions and
  match are those of the plain comparison.
- **A zoom on the changes: a crop, not an enlargement.** A diff image of a whole page draws small in a terminal, with the change a few cells wide.
  `ImageSnapshotOptions.ZoomOnChanges` (off by default, on for a comparison) writes `{name}.zoom.png`: the diff cropped to the union of the changed
  regions plus 32 pixels, at its own size. A first version enlarged the crop up to 8x; it showed the change big, but blown-up pixels hide what a
  screenshot shows and say nothing the crop does not, so pixels stay 1:1. One crop, not one per region: a second place far from the first would make
  the crop most of the page, and then there is no zoom (more than half the image's area: the diff already shows it). The report names both files
  and draws the zoom, **enlarged smoothly in the terminal only**: a 1:1 crop of a few dozen pixels draws tiny on a screen with small pixels,
  so the terminal drawing fills a 60 by 12 cell box (bilinear, `AllowUpscale`), while the file on disk stays a plain crop.

## The macOS browser job leaves a log (#64)

- The job froze with no log, so the cause is unknown; this change only makes the next freeze readable. `dotnet test` gets `--timeout 6m` (the run ends itself, naming the tests still running, before the step's 10 minute
  limit), `--output Detailed` (every test is listed as it finishes, so the last line is where it stopped) and a diagnostic log, uploaded with `if: always()`. TUnit ships no hang dump, and a
  per-test `[Timeout]` would only guard tests that start; the global timeout covers a hang in the host. A runner that freezes as a whole answers nothing, and then only the uploaded log of an earlier step helps.

## Inline snapshots in inherited tests (#40)

- **Nothing to build: inherited tests already work**, and the issue's own suggestion ("accept could write the literal only when every derived case agrees") is what accept does. Each
  `[InheritsTests]` class has its own runtime-class folder, so each writes its own received record for the base's one literal, and `Rewrite` writes it when the records agree. What was missing was the
  explanation: the docs covered data rows only, and the refusal said "test cases" without naming derived classes. Both now say it, and a test runs an inherited inline snapshot in two classes.

## Path scrubbers (#39)

- **`Scrubbers.Path(root, replacement)` and `Scrubbers.TempDirectory()`**, returning `Func<string, string>` like `Scrubbers.Regex`; they do not number what they replace, since the replacement is a name the
  reader gave (`{repo}`).
- A root matches only as a whole folder name, in either separator, with the JSON-escaped `\\` form too, and what follows it up to whitespace, a quote or `<>|*?:` is the rest of the path, written with `/`.
  Text after the path is never touched, so a backslash elsewhere in a message survives. Case is ignored on Windows only, as the file system does.
- `TempDirectory` also scrubs the resolved temp folder, because macOS reports `/var/folders` and `/private/var/folders` for the same place. A drive-letter path from an in-memory file system is
  a different problem (the text names a folder that does not exist here); it is documented as a `Path("C:/docs", "/docs")` call, not guessed.

## HTTP assertions take `TreeDiffOptions` (#35)

- `HttpFileTest.RunAsync`, `MatchHttpFileSnapshot`, `MatchHttpSnapshot` (response and string) and `HttpFileSnapshot.Match` take a `TreeDiffOptions? diff`, as the JSON and YAML assertions do,
  and `HttpSnapshot.FormatWith(diff)` builds the format. Scrubbers (`SnapshotOptions`) were reachable already except through `HttpFileTest.RunAsync`, which now has them too.
- **Paths are rooted at the sections**, because the format's tree is a sequence of `{request, status, headers, body}`: `$[*].body.hits[*].score`. Rewriting them to be relative to the body would
  hide that a header or the status can be ignored the same way (`$[*].headers.x-request-id`).
- `diff` comes after `because` on the assertions so positional callers keep working. On `HttpFileTest.RunAsync` the two new parameters sit before `cancellationToken` (CA1068 wants it last),
  so a caller that passed the token positionally as the third argument must name it.

## HTML: whitespace in preformatted content (#36)

- **Everything inside `pre`, `textarea` and `listing` is printed and compared exactly.** AngleSharp's pretty printer turned each newline in such an element into a space and
  indented before a child element, so a code block's line structure was lost from the snapshot, and AngleSharp.Diffing keeps whitespace only for text that is a *direct* child of
  `pre`, so the usual `<pre><code>` block was compared collapsed too: a change that only moved newlines did not fail. `WhitespaceKeepingFormatter` (a subclass of the pretty printer
  that hands text, open and close tags below a preformatted element to the plain HTML serializer, and keeps the closing tag of the element itself off a line of its own) prints
  it, a specialised Diffing comparer compares text in the subtree ordinally, and the failure message prints a node the same way. The serializer's rule that content which starts with a newline
  gets an extra one after the start tag is the plain serializer's, so a print and a reparse are stable (a property test generates `pre` and `textarea` with newlines).
- **No option to collapse it again.** It is HTML semantics, and the issue asked for it by default. Verified files with a `<pre>` change once and need accepting.

## HTML: `Select` keeps every match (#37)

- **`Select(selector)` prints all matching elements, `SelectFirst(selector)` the first.** `Select` silently used `QuerySelector`, so `.Select(".card")` over four cards verified one and a regression in the
  other three passed. Printing every match is what the word says; the old behaviour stays one call away. This changes verified files for any selector that matched more than once (they gain the
  other matches and need accepting), so the PR is labelled `breaking`.
- A match inside another match is skipped: its text is already part of the outer match's content. Removals, attribute removals and transforms run per matched element. A selector that
  matches nothing still throws.

## Stale received files (#38)

- **A received file older than its project's latest run is stale.** A passing assertion deletes its own received file and a failing one writes it again, so a received file
  the latest run did not write was left by an earlier run (a mutation run and a revert, a filtered run). The run manifest, which is written once per test process into the
  project's received folder with the run's start time (second resolution, and a file written during the run is never older than it), is the clock: discovery marks a
  file whose last write is before it. No manifest, no staleness. It cannot tell a leftover from a legitimate pending file from a filtered earlier run, so it is a mark and a
  guard, not a ban.
- **`accept --all` does not take stale files; `--include-stale` does, and a key always does.** Accepting overwrites a verified file with output nobody has just seen,
  and `--all` is the call an agent makes without reading. It lists what it left and exits 1, as any pending snapshot does. By key the person named it (the note says
  it was stale), and `status`, `diff` and `review` mark it. This changes `--all` for anyone who ran it after a filtered run.

## The arguments hash and line endings (#41)

- **`\r\n` and a lone `\r` are `\n` in the text that is hashed.** A multi-line string argument from a C# raw string literal has its source file's line endings, and a Windows
  checkout (`core.autocrlf`) turns them into CRLF, so the same test was named for a different hash on each OS and a verified file committed from one was "new" on
  the other. Normalising the whole text before hashing covers strings, collections and an object's `ToString()`, and only those two endings change: not
  `ReplaceLineEndings`, which would also rewrite U+2028 and the like and move more hashes. An argument without a `\r` hashes as before. Verified files that were named for a
  CRLF hash (written on Windows from a CRLF checkout) are named differently now and need renaming (`snap orphans` lists them, the new name is in the failure).

## File data sources and TUnit's analyzer (#71)

- **`[SnapshotFiles]`, `[HttpFiles]` and `[JourneyFiles]` are untyped data sources.** They were `DataSourceGeneratorAttribute<TestDataRow<SnapshotFile>>`, and TUnit's analyzer
  (TUnit0001, an error by default) compares that type argument with a test's `SnapshotFile` parameter and rejects every consumer's test, though TUnit unwraps the
  row at runtime. They now derive from `UntypedDataSourceGeneratorAttribute` and yield `[new TestDataRow<SnapshotFile>(...)]`: the analyzer cannot see the
  element type, and TUnit still takes the display name (`Run(basket/empty)`) and the `@tags` categories from the row (checked with a consumer project at default
  severity, and by filtering on a category). Our own tests had hidden it behind `dotnet_diagnostic.TUnit0001.severity = none`; that is gone, so with
  `TreatWarningsAsErrors` this repository's tests fail to build if the analyzer ever objects again. The skills no longer tell users to suppress it.

## Shared rules and line rules (#77)

- **A shared `include?` file's rules are stale only where they could have applied.** `--record` writes the rules of every journey into one file, and
  every journey includes it, so each journey saw the others' rules as stale. A rule in an `include?` file is now checked only when its `## heading`
  matches a section of this run; under a heading that matches and explaining nothing it is stale as before. The file's own rules stay strict (a
  heading that matches nothing is a renamed or misspelt step, which is what staleness is for), and `include` and folder files are never stale.
  `--prune` follows: it removes only what is stale for the run, so pruning one journey no longer deletes another's rules from a shared file.
- **A changed text is excused line by line.** A read's `text` (or a response's text body) that gained a line was a `changed text` of the whole value, which
  no rule could name, and its suggestion was a truncated pair of first lines. A change of a multi-line text is now compared by lines (the line differ's
  removed and added lines); `added text "line"` and `removed text "line"` (a quoted glob or a regex, `ignore text "..."` for either) name them, every
  changed line must be named or the change is unexplained, and the rules are marked used only then. The suggestion names the lines. A line rule never
  excuses a whole text that came or went, and `text "name"` in a journey is still an accessibility node: the two never meet, one is under `tree` and the
  other is the `text` key.
- **`{name}` in `--record` and `--prune`** is the file's name, so each journey can keep its own file of differences.

## HTTP: event streams (#34)

- **`text/event-stream` bodies are written as `events:` and parsed into the section's `body`**, a sequence of `{event, id, retry, data}` maps, `data` a JSON tree when the payload is JSON and a string
  otherwise. Under `body` (not a new key) so everything that reaches JSON bodies reaches events without change: `IgnorePaths` (`$[*].body[*].data.x`) and `.differences` rules (`body $[*].data.x`).
  An MCP server's whole JSON-RPC message sat on one quoted line, so one changed field rewrote it.
- **Lossless or quoted.** Only fields the format can write back exactly are structured: `event`, `id`, `retry` (single line, non-empty) and `data`. A comment line, a repeated field, empty data or
  several `data:` lines that are not JSON when joined (the event stream's own rule joins them with newlines) leave the whole body quoted text as before, so no stream is ever read wrongly.
  Field order in the file is fixed (`event`, `id`, `retry`, `data`); the stream's own order carries no meaning.
- Shape mode leaves a stream as `text: text/event-stream`, like any text: the shape of the events is not a request anyone made.

## Chrome GPU flags did not stop the macOS freeze (#64)

- `--disable-gpu --disable-dev-shm-usage --disable-background-networking` were tried on the macOS browser job (#90). The job passed on the pull request and froze on `main` straight after (run 43092595500, 15 minutes,
  cancelled, no log), as before, so the flags were taken out again along with `NULLEAN_SNAPSHOTS_CHROME_ARGS`. The freeze takes the whole runner: no timeout, log or artifact inside the job survives it,
  and nothing observed ties it to Chrome rather than to the macOS runner image. #64 stays open; the job stays non-gating.

## macos-14 is not an experiment we can run (#64)

- The browser job on `macos-14` (#92) never ran: GitHub cancelled it in the second it started on `main` (run 43104320259) and after three minutes on the run before, while every other job of those runs passed. That says
  nothing about the freeze, so the job is back on `macos-latest`. The two freezes that were real (runs 43087327143 and 43092595500) ran 15 minutes with no newer commit on `main` to cancel them.

## The macOS browser tests run one at a time (#64)

- Bisecting by test class and then by test (throwaway PR #98) showed that every `JourneyCompareTests` test passes alone and the whole project passes with `--maximum-parallel-tests 1` (2m49s), while with the default
  parallelism the job froze the whole runner on the last 4 runs. The freeze is therefore load, not one test: several tests at once start Chrome pages, a local server and screenshot work on a small macOS runner.
  The job runs the project serially. If it freezes again the cause is not parallelism and this goes back; if it stays green over many runs, #64 can close. Only the macOS job is serial; local runs and the
  other operating systems keep the default.

## Public API snapshots compare APIs, not trees

- `Nullean.Snapshots.PublicApi` implements `SnapshotFormat` directly rather than `TreeSnapshotFormat`. The tree differ reports `$.a.b` paths and value changes; an API change needs more than that: who it breaks (callers, implementers, inheritors), whether compiled code or only source, and the version change it asks for. `Nullean.PublicApi.Diff` already compares two parsed `.api` files that way and the parser knows each declaration's line, so the format uses them and the planned overridable path renderer for trees was not needed.
- When the two files describe the same API but are written differently (another version of the writer), the comparison finds nothing, so the failure shows the text diff instead, under "The API is the same, written differently".

## Every package's public API is a snapshot

- `PackageApiTests` keeps a `.verified.api` per package, read from the net11.0 build. A pull request that changes an API then shows it as a diff of that file, and the failure before accepting says which version change it calls for, so the release label is not a guess. One test project references every package for it; the CLI is left out, since its contract is its commands, not its types.

## Object snapshots

- **A package of its own, `Nullean.Snapshots.Objects`**, reflection over public properties and fields written as YAML, then compared by the YAML format.
  `MatchJsonSnapshot` already snapshots an object, but needs System.Text.Json to be able to write it: a cycle or a `System.Type` throws, and a set
  comes out in hash order. This one is for those graphs; the JSON one stays the choice for a type that serialises.
- **YAML, not JSON, as the text.** Maps compare by key and a path points at a line in a file a reviewer reads; the YAML package already does both.
- **Reflection, and AOT.** The package keeps `IsAotCompatible` and its analyzers on; `Dump` and `MatchObjectSnapshot` are `[RequiresUnreferencedCode]`.
  Checked with a native AOT app (osx-arm64, .NET 11 SDK) dumping nested records, a dictionary, a `HashSet<Uri>`, a property declared `object` and a cycle,
  against the same program on the JIT: reading the *root* type's members worked, but (1) the members of every type reached only through another
  object were gone (`Inner: {}`), and (2) a `HashSet<Uri>` came out unsorted, because trimming removes `ISet<>` and `IReadOnlySet<>` from
  `Type.GetInterfaces()`. So: `Include<T>()` has `[DynamicallyAccessedMembers(PublicProperties | PublicFields)]` on `T`, which is what makes the trimmer
  keep a type; the root type is included for you; sets are found by type (`HashSet<>`, `ImmutableHashSet<>`, `SortAsSet`) and never by interface, so a normal and an AOT run
  give one text; and under AOT (`!RuntimeFeature.IsDynamicCodeSupported`) a type with no public members that was not included throws and says
  which, rather than dumping `{}`. With every type included the AOT output was identical to the JIT's. A type that really has no members needs
  `Include` under AOT too. Not done: a source generator for a warning-free path, as `JsonTypeInfo<T>` is for JSON.
- **Cycles are a marker string,** `"<cycle to $.Path>"`, not a YAML anchor: the point is a stable, readable line, and an anchor would make the diff of two
  graphs that differ in what they share much noisier. A shared object that is not a cycle is written in full each time.
- **Exceptions from properties are named by type only.** The message differs between operating systems (and cultures), and a snapshot that differs by OS is the problem this
  package should not add to.

## HTTP: generated cases and an oracle (#121)

- **`# @each` is a comment directive, not a `{{$each}}` template expression.** A `{{ }}` reference yields a value inside one
  request; expanding a request into several is a property of the request, like `@expect` and `@timeout`, so it sits with them
  and a `.http` file stays valid for other tools (an unknown `@` word is a comment elsewhere). The variables a case binds are
  used with the ordinary `{{name}}` syntax.
- **Expanded at run time, not parse time.** A data file is read when the run starts the request, because parsing never
  reads files (`Validate` reports a missing one). `HttpFileRequest` stays one request with `Directives.Each`; the runner
  loops over its cases, so `Requests`, `Index` and `Line` keep meaning what they did.
- **Inline values bind one variable; a data file binds several.** Inline lists of tuples need a quoting grammar of their own
  for little gain, and a matrix is several `@each` lines. A data file is JSON only (rows are objects by name or arrays by
  position), because a JSON fragment (an object, a number) is the common value and JSON keeps it as its text.
- **Case order and labels are the keying.** Cases run in data order, the last `@each` varying fastest. A section's heading is
  the request as written plus `[name=value, ...]` (values cut to 40 characters, control characters to spaces) or the row's
  `$case`; a repeated label gets ` #2`. One verified file per `.http` file, one section per case, so a regression in case 37
  is that section's diff and `snap accept` still has a single key per file. Separate verified files per case were rejected:
  444 cases would be 444 files and orphan bookkeeping for no extra precision. The labels are values, not indexes, so
  inserting a case moves no other case's heading; a case whose label must survive its values changing says so with `$case`.
- **A case variable beats `Variables`, the file and the environment.** Otherwise a `--var` of the same name would make every case
  send one request.
- **Deterministic without a sampler.** The expansion has no randomness, so the same data is the same cases in the same order.
  Random values inside a case use `HttpFileRunOptions.Random`, as everywhere. There is no `@sample N`: a data file is the way
  to pick a seeded subset, generated by the caller's own seeded code.
- **The oracle is a delegate on the options, run over every response.** `Func<HttpFileExchange, string?>`: a reason when the
  property breaks, `null` when it holds. It runs after the request's `@expect` lines (a pinned expectation is clearer than the
  property failing second), for every exchange, `@each` or not, and the exchange's `Case` lets it tell cases apart. A reason is
  a failed request like an unmet `@expect`: the run stops there, in both transcript modes, redacted, with the response in the
  transcript. `TranscriptMode.Off` is how a run has no pinned value, so no new mode. An oracle that throws propagates: a bug
  in the property must not read as a response failure. Without `@continue-on-failure` the run stops at the first violation;
  with it the violation is recorded like any other failure and the run goes on (see the continue-on-failure section below).
- **Public API:** `HttpFileEach`, `HttpFileDirectives.Each`, `HttpFileExchange.Case`, `HttpFileRunFailure.Case`,
  `HttpFileRunOptions.Oracle` and `HttpFileSnapshotOptions.Oracle` are added; nothing changes for existing callers.

## Continue-on-failure for `@expect`

- **A per-request directive, `# @continue-on-failure`, and no file-level mode.** The default stays the first failure stopping the run. A file-level switch would need the file header's metadata parsing (shared with journeys) and a way to turn it off per request; the per-request directive composes with the existing ones and a probe matrix only repeats one comment line. A file-level mode can be added later on top of the same runner loop.
- **It covers every failure of that request, not only `@expect`:** an unresolved reference, a send error and a timeout are recorded and continued past too. A refused write in a read-only run is not: it stays a stop, whatever the request says, so a read-only run can never be talked into more.
- **`HttpFileRunResult.Failure` becomes the first of `Failures`.** Consumers that read `Failure` (snapshot, compare, CLI) still see a failed run and exit non-zero; a continued failure must never read as success, so `Succeeded` is false when any request failed. Only `HttpFileSnapshot` lists all of them (`N requests failed:`); a single failure keeps its "Request stopped at" message, and site compare reports the first.
- **`@continue-on-failure` covers `@each` cases and the oracle.** The directive is on the request, so it applies to every case: each
  failed case (an unmet `@expect` or an oracle reason) is its own entry in `Failures`, labelled with its case, and the next case
  runs. Without the directive the first failed case stops the run, as before. A refused write in a read-only run still stops.

## Run scope for .http runs (#127)

- **One reusable component, `HttpRunScope`, in Nullean.HttpFileParser.** `Check(method, uri, body, declaredRead)` takes plain values and returns a
  refusal or `null`, so the runner uses it and so can anything that builds requests itself (a generated or fuzzed case from #121 is not implemented here;
  it can call `Check` before sending, or hand the same scope to the runner). The runner calls it on the resolved request, after variables and the
  body are rendered and before anything is sent, and again on every redirect hop (a redirect is a new request to a target nobody wrote in the file).
- **Empty means unrestricted.** No `--allow`, `--write-path` or `--write-field` gives no scope, so existing runs are identical. A scope's parts are
  independent: a write path alone leaves hosts open. The hosts are an allow-list, not "the base URL's host plus": `snap http run` has no base URL, and
  a file's `{{host}}` comes from an environment, so the list is exactly what was given. `snap http compare` adds the baseline and target hosts, but only
  when `--allow` is given, as `journey run` allows the base URL's host on top of `--allow`.
- **The resource scope applies to writes only** (not GET, HEAD, OPTIONS) and not to `# @readonly` requests, which have declared they read; the host
  list applies to everything. This follows what `--read-only` already means by a write.
- **Fail closed.** With a field rule, a body that is not exactly one JSON document (empty, NDJSON such as `_bulk`, invalid UTF-8), or a missing or
  non-matching field, refuses the request; absence is never a pass. Every field rule must match.
- **Patterns are globs, not regular expressions:** `*` is any characters except `/` (any characters in a field value) and `**` any characters;
  paths are matched unescaped after `Uri` has collapsed dot segments, so `/run1-a/../other` cannot satisfy `/run1-*/**`. Hosts are `host`, `*.host`
  (subdomains only) or `*`. Not done: matching query-string parameters, selecting several values with a wildcard JSONPath, and scoping journeys' resource
  (journeys keep their host list).
- **A scope refusal is checked per `@each` case and is never continued past.** Every generated case goes through the same check, so a case
  whose value points at another host is refused with its label in the message. `@continue-on-failure` (#128) does not apply: a request
  outside the scope usually means a wrong target, and a scoped run is a safety limit, like the read-only refusal, so the run stops at the
  first refusal, whatever the request says. The requests refused are never sent in either case.

## Secrets from a command, and the authenticated proxy

- **A command, not an OAuth client.** `CommandSecretProvider` (in `Nullean.HttpFileParser`, no dependencies) runs a program, takes its trimmed stdout as the secret and caches it for a lifetime; anything that can print a token plugs in, and Snapshots needs to know nothing about OAuth. It runs without a shell (arguments are not re-parsed), has a 60 second timeout, and a failure is a `SecretProviderException`, which the runner reports as a failed run naming the secret. The message carries the exit code and the first line of stderr, never stdout, so a token printed alongside a failure is not leaked. It is wired in through the existing `Secrets` function (`CommandSecretProvider.Lookup`) so `$secret`, environment secret providers and redaction need no change. Not done: a CLI flag or `.http` syntax to declare a provider; the library hook covers tests, and a flag can follow once the shape is wanted.
- **The proxy lives in `Nullean.Snapshots.Http`, on `HttpListener`.** It is a standalone fixture with no dependency on any external-check command. `HttpListener` is in the BCL (no ASP.NET reference, AOT clean) and the test servers already use it; it binds `127.0.0.1` on a free port. Header values are functions, read per request, so a provider's renewed token is used.
- **Hop and framing headers are the proxy's, not the client's or upstream's.** `Host`, `Accept-Encoding`, `Content-Length`, `Content-Encoding`, `Transfer-Encoding` (and `Connection`, `Keep-Alive`, `Proxy-Connection`, `TE`, `Upgrade`) are never copied in either direction. The upstream call decompresses itself, and the client gets the decoded bytes with a length computed from them: forwarding either side's encoding headers is what made one side's decompression desync the other's framing. Bodies are buffered whole for that reason; streaming is out of scope. Header names match with `OrdinalIgnoreCase`, and an injected header replaces the client's own of the same name.
- **Injecting an environment variable is not part of the proxy.** The issue says "header (or env var)"; a proxy sits between processes and has no environment of its own to set, and the caller who launches the tool already controls its environment. Only headers are injected.
- **A failing command is an ordinary resolve failure, per `@each` case.** `SecretProviderException` becomes a failure of the request (naming
  the secret, never the output); on an `@each` request every case resolves its own secrets, so each case reports it with its label, and
  `@continue-on-failure` (#128) continues past it like any unresolved reference. The provider caches its value until it expires, so a
  failing command is run again for the next case only because a failure is not cached.

## Process snapshots (#124)

- **In the core package, not a new one.** `ProcessSnapshot`/`ProcessCommand`/`ProcessResult` are `System.Diagnostics.Process` plus text rendering: no dependency, AOT-safe, so they
  sit next to `SnapshotFormats.Text` rather than in a package that would carry one type. The `.process` format is text compared line by line; the extension keeps these
  files apart from `.txt` for `snap` and for readers.
- **Argument list only.** `ProcessStartInfo.ArgumentList`, never `Arguments`: there is no shell string to quote wrongly. The CLI takes the command after `--`.
  The CLI's argument parser has no `--`, so `Program.cs` splits the arguments at the first `--` of `process run` and hands the rest over untouched; without `--` the command
  is positional and cannot carry arguments that start with a dash.
- **Run and capture only.** Reducing or scrubbing output stays the caller's job (`Render(result, reduce)`, scrubbers). A non-zero exit is part of the snapshot, not a failure: callers pin it
  (`exit: 1`) or assert on `ExitCode`. The environment is not rendered, the argument list is, so secrets belong in the environment.
- **A timeout is a result, a cancellation is an exception.** On the timeout the process tree is killed (`Kill(entireProcessTree: true)`) and the snapshot says `status: timed out after Ns`
  with the output until then; a descendant holding the pipes open is waited for at most 5 seconds. A program that cannot start is `status: could not start` without the
  OS's message, which differs per platform. The default timeout is 60 seconds.
- **`snap process run` needs `--snapshot`.** A command has no source file to key by, unlike a journey or `.http` file, so the caller names where it is pinned (a path in a test project;
  the file need not exist). It follows `snap http run`: received files for `snap review`, never accepts, no run manifest. Not done: running several commands from a file.
- **Safe by default: no inherited environment, redaction, an output cap.** A pull request could pin `env` into a verified file, or print a secret in a failing diff in a public log, so the
  defaults are the safe ones rather than a switch to find. The program gets `PATH`, `HOME`, the temp folders, the locale and the Windows system variables plus `Environment`;
  `InheritEnvironment` (`--inherit-env`) opts in to the rest. Values in `Redact` (`--redact-env NAME` reads the value from this process) and the values of secret-named variables
  (name contains TOKEN, SECRET, PASSWORD, PASSWD, PASSPHRASE, CREDENTIAL, APIKEY, PRIVATE_KEY, AUTH, BEARER, COOKIE, SESSION or ends in KEY) that are explicit or inherited become `<redacted>`
  in `ProcessResult` itself (stdout, stderr, the argument list), not only in `Render`, so a caller that reads `StandardOutput` is covered. Exact-value matching only: encoded or split secrets
  are not found, and the docs say so. `MaxOutput` defaults to 1,000,000 characters per stream; the stream is drained, not buffered, and when it is cut the last `longest secret - 1` characters are
  dropped before redaction so a secret straddling the limit leaves no prefix. Not done: bounding the failure message printed in CI.
- **`--allow-command` is a list of program names, matched as written.** It follows `--allow` of `snap http run` (repeatable, `*` wildcard, empty allows everything, a refusal fails the run
  and starts nothing) so there is one model, but it matches `command[0]` whole and ordinally and never resolves it: resolving through `PATH` would let a program earlier on the path or a
  `./dotnet` in the repository pass for `dotnet`, and the point is that the caller names what a workflow may start. It is a limit on which program starts, not a sandbox (an allowed
  `bash` runs anything), and the docs say so. A refusal is a failed case in the JUnit report and an annotation at the `--snapshot` path, so a reviewer sees it where a mismatch would be. Exit 1,
  like an `--allow` refusal, not 2: the invocation is well-formed, the run is what is refused.

## Tolerated differences

- **A format can call a difference too small to fail.** `SnapshotComparison.Tolerated` is false by default, so every existing format still fails on any difference. The first user is `Nullean.Snapshots.Relevance`: rankings against a live index move for reasons that are not a code change, and a person should not have to accept each move to keep a build green.
- **A tolerated difference still writes the received file.** The assertion passes, `snap review` lists the file, and accepting it moves the verified file as usual. Silently passing would hide the drift; failing would make the ratchet unusable against live data.
- **The note is on the result, not in an exception.** `SnapshotResult.Note` carries the same text a failure message would, and the AwesomeAssertions package writes it to the console, which a test runner captures as test output. It is an `init` property on both records, so the change adds API and breaks no constructor or `Deconstruct`.
- **It never applies to a missing verified file, to a match, or to accepting.** A new snapshot must still be accepted on purpose, a match deletes a stale received file, and accepting writes the verified file as before. Only the file path (`Match`, `MatchFile`) honours it; inline snapshots do not, since they have no received file.

## Relevance snapshots

- **The engine is judy, in its own repository.** Judgement sets, metrics, gates and the paired test belong to a search-relevance tool that is useful without a test framework: `judy` is a CLI that runs in CI, scores a live cluster and drives an LLM judge. `Nullean.Snapshots.Relevance` is the thin layer that runs a set in process and keeps the result as a snapshot. judy does not depend on this repository, and `snap` gets no `relevance` command, since `judy` is that command.
- **Noise passes, a real regression fails.** A relevance run against a live index moves for reasons that are not a code change. A ratchet that fails on every moved rank makes the test unusable, and a test that never fails protects nothing. The format uses `SnapshotComparison.Tolerated` and judy's paired randomization test on the main metric (the first `ndcg@k`): a drop with p < 0.05 fails, anything else passes with the received file written and a note.
- **What always fails.** Queries added or removed, since a change to the set must be accepted on purpose and would otherwise be compared against different queries. A failed search, since a cluster that is down must never look like a pass. A changed metric list. And any difference in a `Scorecard`-detail snapshot, which holds no per-query data for the test.
- **Compared by query, and one line each.** The snapshot keeps `results` as a map keyed by query id, so a difference is reported by query and a reordering is not a difference. A query is an array whose positions a `columns` header names once (`salon chair: [2, 0.6309]`), because the first form, judy's results YAML with seven metrics, `mode` and an empty `hits` list per query, took twelve lines a query and made a snapshot of a few hundred queries unreviewable. The verdict reads one metric per query (the main `ndcg@k`) and the scorecard keeps the means, so the other metrics are not stored. Rows, not columns: a rank that moves must stay a one-line diff. A third position appears only for `stale` or `failed`. This replaced the first layout within one minor version, so the old text is not read back: an old snapshot fails as a difference and is re-accepted.
- **Machine-dependent text stays out.** The request hash follows the request's JSON text and an error message follows the machine, so `Ranks` and `Hits` leave the first out and write the second as `failed`. The scores keep four decimals, three in a `Scorecard` snapshot.
- **Human labels only.** The package scores what a person judged. LLM labels are a judy CLI feature with a cache file and a review step; they do not belong in a test that must give the same answer tomorrow.
- **`.differences` is not used.** Rule files apply only when two sites are compared, never to a verified file, and a list of expected rank changes would need editing on every index refresh. The tolerance rule does that job. Not done: letting a rule file excuse a named query.
- **One dependency, justified.** `Nullean.Judy` is the only new package reference. It is AOT-compatible and itself depends only on SharpYaml.

## `--deny-pattern` and `--project` on `snap http run` and `compare` (#146, #147)

- **`--deny-pattern` is the existing `Oracle`, built from regular expressions, not a new check in `HttpRunScope`.** The scope runs on the request before it is sent; a body check needs the response, and the runner already has the hook that runs after each response and each `@each` case, after the request's own `@expect` lines. So it composes with `@continue-on-failure` and `@known-fault` exactly as an oracle does, and fails as `oracle: ...`.
- **Regular expressions, unlike the globs of `--allow`/`--write-path`.** A deny rule searches free text for a shape (`at .*:line \d+`), which a glob cannot express. An invalid pattern is a usage error; matching has a 5 s timeout, reported as a failure rather than a hang.
- **The reason names the pattern and never the matched text**: the point of the check is that the text must not leak, and a CI log or JUnit report would otherwise carry it.
- **`compare` now passes `Oracle` to both site runs.** `HttpSiteComparison` rebuilt the options field by field and dropped it, so an `Oracle` set on `HttpCompareOptions.Run` was silently ignored. A C# caller that set one now gets it enforced; that is the documented behaviour.
- **`--project <folder>` replaces the csproj walk for the whole run; it does not search first.** One folder per run keeps the keys and received files predictable. The project name is the folder's name, received files go to `obj/snapshots/received` there. `snap http load` needs nothing: it writes no snapshots and never touches the resolver. `snap journey run`/`compare` have the same walk; they got `--project` in a follow-up (below).
- **Not done: `@expect-if <condition> then <expectation>`**, the lower-confidence companion idea in #147. It needs a condition grammar of its own and is a separate change.

## Test projects run in parallel (#150)

- **`mise run test`, `ci.yml` and `nightly.yml` run one `dotnet test` over the solution** instead of a loop over projects. The loop existed so a failure named its project; the run summary of Microsoft.Testing.Platform already does (`<project>.dll ... failed with N error(s)`), so nothing is lost, and projects no longer wait for each other.
- **It depends on every test server binding its own port.** The servers used to pick a free port, release it and bind it again, which two projects running at once could race for; they now bind port 0 in Kestrel (`tests/Shared/LoopbackHost.cs`). A new test server must do the same: a port picked first and bound later reintroduces the flake.
- **`macos.yml` is unchanged.** Its browser project runs serially for the freeze in #64, and its other projects run in the same job for the same runner reasons; whether they can run in parallel there is a separate question.

## `--project` on `snap journey run` and `compare`

- **The same flag, the same helper.** `JourneyCli.TryAnchor` resolves `--project` for the `snap http` and `snap journey` commands alike, so the meaning is one thing: relative to `--root`, a missing folder is a usage error (exit 2), the project is named after the folder, and received files go to `obj/snapshots/received` in it.
- **It travels in `JourneyRunArgs`**, with the other options of a run, so `run` and `compare` need no new parameter. `RerunCommand` repeats it, so the command a failure prints reruns against the same snapshots.
- **Without it a journey outside any csproj does not run**, and the run reports that as `Journey did not run: ... no *.csproj in any folder above it` (exit 1), where `snap http run` throws; that difference is how each runner already reports a journey or file it cannot start.

## `@expect-if <condition> then <expectation>` (#147)

- **Both halves are `@expect` arguments, parsed by the existing parser.** A condition is an expectation used as a test: it holds or it does not. So the directive needs no condition grammar of its own, every kind and `not` form works in either half, and a new kind of `@expect` is a new kind of condition for free.
- **A condition that does not hold passes; it is not skipped or reported.** The point is an assertion that is true of some responses (a 401 carries `WWW-Authenticate`) and silent about the rest, so the same request can be checked across an `@each` matrix or a status that varies. A directive whose condition never holds is not flagged: a stale `@expect-if` looks like a passing one, the same as an `@expect` for a header the server stopped sending would not.
- **It is an `HttpExpectation`**, so `@known-fault`, `@continue-on-failure`, `@each` and the oracle ordering apply with no change in the runner, and `Directives.Expectations` lists it with its text. The failure names the condition and the expectation's own reason.
- **`then` splits at the first standalone word outside a JSON string.** A value written bare that contains ` then ` is ambiguous and splits early; quote it. The alternative, a separator symbol, would be a second operator vocabulary beside the words every other directive uses.
- **No nesting, no `else`, no `and`/`or`.** `@expect-if` is not a valid half of another, and several conditions on one outcome are several lines. `transport refused` is rejected in either half because a refused request has no response to test.

## `snap report`: a page of the changes, built to leave the machine

- **One page, no server, no network.** GitHub's pull request artifacts take Markdown or self-contained HTML, and a CI artifact or an email takes the same file, so the report is one HTML file with its style, script and pictures inline. Markdown was rejected as the format: it cannot show a swipe between two screenshots, and a picture that is a separate upload has to be sized and attached by whoever publishes it.
- **Each picture is in the page once.** Side by side, swipe and onion skin are CSS and a range input over the same two `<img>`s (`data-mode` on the container), so the modes do not triple a page that already carries a size budget (1.5 MiB a picture, 6 MiB in all; GitHub's own sample stops at 4 MB a picture).
- **The report is data first.** `ChangeReport` (core, internal) holds text that is already masked and pictures that are already re-encoded; `HtmlReport` only prints it. `ChangeReportBuilder` (CLI) is the one place that reads files and so the one place that masks and re-encodes, which is where a later `workflow_run` publisher re-validates data that came from a fork.
- **Masking is not optional and runs before the diff.** Both sides are masked and then compared, so a rotated secret shows as no difference rather than as two values. The page says "differ only in values masked in this report" for that case. The count includes the verified side's values.
- **Pictures are decoded and encoded again** rather than filtered chunk by chunk: the encoder writes only what it knows, so an unknown ancillary chunk, an `eXIf`, or bytes after `IEND` cannot survive by being missed. The cost is that the picture is the codec's encoding, not the test's bytes, which is invisible in a report. The Images package makes its `Png` internals visible to `snap`, as core does, because the CLI ships its own copy of both assemblies.
- **A strict policy in a `<meta>`.** `default-src 'none'; img-src data:` and the page's own style and script by SHA-256 of exactly the text that is rendered. No `unsafe-inline`. Nothing from a snapshot is ever markup, so the policy is a second line behind the encoding, and it is what stops a future change that forgets to encode from becoming script. It is not verified against GitHub's artifact viewer, which may add its own sandbox or policy.
- **Stale received files are left out.** They are output of an earlier run (a mutation run, a filtered run); publishing them would describe code that is not on the branch.
- **No report when nothing differs, and exit 0 either way.** A report that says "nothing changed" is noise on a pull request; `snap status` is what fails a build.
- **Not in this change:** a tree-difference table for JSON and YAML (the CLI is file-level and does not parse them; the page shows the line diff), a side-by-side text diff, the verdict banner of public API snapshots, and publishing to a pull request.

## `snap report --pr-artifact`: publishing, and what it refuses

- **`snap` publishes itself, with a plain HTTP call.** The API is `PUT /repos/{repo}/pulls/{n}/artifacts/{name}` with `type`, `commit_oid` and `body`, which is what GitHub's own sample calls, so no `gh` extension has to be installed and the token is the job's `GITHUB_TOKEN`. The cost is that the call follows a preview API and may change; every failure of it is a warning, so a change breaks the report, not the build.
- **Only when something differs, decided before any request.** `snap report` builds nothing and sends nothing when no snapshot is pending. Whether an old report disappears after a fixing push rests on GitHub's rule that a pull request lists the versions of its current head commit; that is read from the extension's documentation and **not yet checked against the live service**. If an old version still shows, the answer is to delete our own artifact by name on a clean run, not to publish a "nothing changed" page.
- **The commit is `pull_request.head.sha` from the event file.** `GITHUB_SHA` is the merge commit of a `pull_request` run, which no later view of the pull request names. Before the write the pull request is read again, and a closed one or one that moved on is refused: a report of an older commit describes code the pull request no longer has.
- **`pull_request_target` is refused, forks are skipped.** `pull_request_target` runs with a token that can write, so publishing there is only safe if the job never ran the pull request's code, which a test job always has. A fork's `pull_request` token is read-only, so a write could only fail; the fork case is the `workflow_run` recipe (a later change), where a trusted workflow renders data the fork's job uploaded.
- **The token is an environment variable, goes to one https host, follows no redirect and is masked in every message.** A response body is never printed beyond its `message` field, cut and with the token replaced. `--dry-run` resolves the pull request and says what would be sent without reading a token, which is how a workflow's wiring can be tested from a fork.
- **The report job is separate in `ci.yml`.** The `build` job also packs what a release publishes, so it keeps `contents: read`; a `report` job with `pull-requests: write` runs only for a same-repository pull request whose build failed, takes the received snapshots from a workflow artifact, and builds `snap` from the branch. That is the shape the fork recipe has, with the artifact crossing a trust boundary there.

## The action, and `v0` tags

- **A composite action at the repository root, installing the released tool.** `uses: nullean/snapshots@v0` runs `dotnet tool install Nullean.Snapshots.Cli` and then `snap report`, so there is one implementation, the CLI, and the action is the five lines of shell that turn inputs into flags. The inputs reach the script through `env:`, never through `${{ }}` in `run:`, and the path of `snap` is a step output rather than `GITHUB_ENV`, which zizmor rejects as a way to run code.
- **`snap` writes the step outputs.** `changed` and `published` come from `GITHUB_OUTPUT`, which `snap report` appends to as plain `key=value` lines of a number and a boolean, so no snapshot content reaches the runner's file. The file is written without a byte order mark: a BOM renames the first output to something no step can read.
- **`snap-path` exists so the action can be tested before a release.** `action-test.yml` builds `snap` from the pull request and runs the action against a failing and a clean fixture with `dry-run`; installing the released tool from NuGet is untested until a release has the command.
- **`create-major-tag.yml` moves `v0` and `v0.<minor>` on a published release,** after `main-green`, as `nullean/assembly-differ` moves its major tag. Before 1.0 a minor release can break, so the minor tag gives a workflow a pin that stays on one minor. A release moves the tags a few minutes before NuGet lists the package, so a run in that window installs the previous tool, which has no `report`; the action's error then names the command, and a re-run works.

## Site comparisons in the report

- **One delivery path.** `ReportDelivery` holds what happens to a built report (write, publish, outputs, the masked values in the log) and `snap report` and `snap journey compare` both call it, so the publishing guards cannot differ between them. The refactor kept `snap report`'s output and tests as they were.
- **The entry grew labels, not a second type.** `ChangeEntry` takes optional `Details` (masked text shown as is), `BeforeLabel` and `AfterLabel` (`baseline` and `target` for a site comparison), and `Command` (empty says nothing: there is nothing to accept). The renderer and the filter stay one piece of code, and a snapshot entry looks the same as before.
- **A screenshot is its own entry, a journey its own.** A transcript difference shows the comparison's message, which is already the unexplained differences and the rules that would explain them, so the page and the console agree. Each differing screenshot has its pictures: baseline and target in the two roles side by side, swipe and onion skin use, then the diff and zoom the comparison wrote.
- **Pictures are read through a view confined to each site's folder.** The received tree is often above the project, so one scope for the root would refuse it; a link that leaves a site's folder is refused instead. They pass the same re-encode and budget (`ReportPictures`) as snapshot pictures.
- **Not in this change:** a per-step view of a transcript, and `snap journey run` (its received transcripts are covered by `snap report`).
- **`snap http compare` shares the session.** `SiteReportSession` opens (checks options before anything runs), collects what differs and delivers, so the two compare commands differ only in what they add. An `.http` entry is the comparison's message under the badge `http`; there are no pictures. `snap http run` and `snap process run` write received files like a test, which `snap report` already shows, so they got no options.

## Pull requests from forks: data, then a trusted publish

- **The fork's job hands over data, never HTML.** `snap report --data` writes `ChangeReport` as JSON (version 1). A page from the fork would have been rendered by code the fork can change (a modified `snap`, or a script that edits the HTML), so its escaping, its policy and its masks would mean nothing. Data is rendered again by the installed, trusted `snap`.
- **The file is input from a stranger.** `snap report-publish` reads it with a depth limit and a size limit, refuses the wrong version, extensions, labels and kinds that are not plain words and picture roles that are not the four, caps counts and lengths, masks all text again with its own environment, and sends every picture through the decode and encode of `ReportPictures` again. The provenance on the page is the trusted job's own: the file's is ignored.
- **The pull request is GitHub's word.** The event's `pull_requests` list is empty for a fork, so the number comes from `GET /commits/{sha}/pulls`, taking exactly one open pull request of this repository whose head is the commit the run tested; none or several is a refusal and not a guess. The data's own claim (number, head commit) must then agree, and the head commit claim is required: a file made for another commit, or by something that did not know the commit, is refused. The existing publish guards (open, head not moved, https, no redirect) still apply.
- **`report-publish`, not `report publish`.** `snap report` is already a command, and a nested one would make the flags of the two ambiguous; a separate command costs a hyphen.
- **A refusal is a warning and exit 0,** as for `snap report`. A workflow_run job that fails because a fork uploaded garbage would be a way to make the base repository's checks red.
- **What this does not prevent** is a fork's tests printing something misleading. The report is output of the fork's code under the base repository's name; the docs say to read it like the fork's logs. Masking and re-encoding make it safe to open, not true.
- **`--data` is on the site comparisons too,** through the same session, so a fork's comparison hands over data the same way.
- **Unverified live:** that `GET /commits/{sha}/pulls` lists a fork's pull request for its head commit, and that the `workflow_run` token may write the artifact. The first is documented GitHub behaviour and the second follows from the token's permissions; neither has been run against the service.

## The report's views: tables, verdict, side by side

- **The formats do the work.** The CLI references the JSON, YAML and public API packages and calls their `Compare` on the masked texts, then shows the lines of `SnapshotComparison.Differences` and its `Summary`. It does not reimplement a tree differ or an API verdict, so the page and the failing test say the same thing. A native AOT publish with the three added is free of trim and AOT warnings (checked, binary 14 MB); SharpYaml and `Nullean.PublicApi.Diff` are the cost in size.
- **A table is two columns cut at the first run of two spaces.** The formats print `path   expected ... actual ...` and `Where  what [verdict]`; the table is that line, split. A line without the gap is a row with one cell, never dropped.
- **Side by side is a second rendering of the same hunks,** hidden by CSS until the script's button asks for it, so a page without script, or a viewer that blocks it, shows the unified diff. It doubles the diff text, which the 400-line cap bounds.
- **Masked twice on purpose.** The texts are masked before the format compares them, so a secret never reaches the table through a parsed value, and each line is masked again after, because a value can be cut or joined by the format's own rendering.
- **Dark only, in the site's palette,** with `data-theme=light` as the one way back. A report is opened on a pull request next to a dark or a light GitHub, and the system theme says nothing about which; the palette of the docs site is the one the project looks like. No web font: the page loads nothing, so it names JetBrains Mono and Space Grotesk and falls back to the system's.

## The report's journey steps, links and logo

- **The logo is an `<img>` with a data URI, not an inline `<svg>`.** The animated lockup carries its own `<style>`, and the page's policy allows a style only by its hash; an `<img>` runs the animation in its own document and needs only `img-src data:`. The SVG is an embedded resource of `Nullean.Snapshots.dll`, so there is one copy of it.
- **Links are built from the job's environment and only for https.** `GITHUB_SERVER_URL`, `GITHUB_REPOSITORY` and the head branch (the pull request event's `head.repo` and `head.ref`, so a fork links to the fork's branch; `GITHUB_HEAD_REF`, `GITHUB_REF_NAME` or `GITHUB_SHA` otherwise). The base is checked by the CLI and again by the renderer, which also links only plain relative paths (no `..`, no `:`, no leading `/`). Received and baseline paths are not linked: they are not in the repository. The trusted `report-publish` job builds its base from the workflow run (`head_repository`, `head_branch`), never from the data file. A fork job whose `--root` is not the workspace root gets repository-root links without the prefix.
- **Side by side is the default,** and the unified diff is the switch. The unified text is still in the page for a viewer that blocks the script.
- **A journey is a list of steps, aligned by position.** The transcript's `## ` headings cut it into steps, and steps are paired by index, so an inserted step shows as a changed step followed by an added one rather than a clever match. The comparison's `$[i]` paths name the step a difference is in, which is what marks it failed; if the message names none, the first differing step is marked, so the page always says where. A message the parser does not know (`IsStructured` is false) is shown whole, as before, so nothing is lost.
- **The steps travel in the fork data** and are validated like everything else there: a state outside same, changed, added and removed refuses the file, counts and lines are capped and the text is masked again.

## A clean run removes the report it published before

- **Outdated is GitHub's word for "tied to an older head", not "fixed".** A push that makes the tests pass publishes nothing (no "all green" noise), so the old version stayed on the pull request, marked Outdated, which still reads as a finding. A run that finds nothing now deletes the artifact it published under its name.
- **Deleted by name, by the same token.** `DELETE .../artifacts/{name}` removes the caller's own artifact (`404`: none, said nothing about; `409`: several, a warning). The caller is `github-actions[bot]` in both the direct and the `workflow_run` flow, so a token never removes what a person or another app published.
- **Only for the commit it ran for.** The same check as publishing: the pull request must be open and still at the run's head commit. An older run finishing late must not delete the report of a newer failing one.
- **A missing data file counts as nothing differed.** In `report-publish` the run either found nothing or did not upload; removing an older report is right in the first and harmless in the second, which only costs a report that the next failing run publishes again.
- **`--dry-run` and no token do nothing,** and a job that is not a same-repository pull request has nothing to remove.

## The report's controls are CSS, the script only adds a slider

- **A viewer that does not run the page's script left the filters dead.** The page's own style evidently applies in GitHub's artifact viewer (the theme shows), and its script did not do its job there. The filters, the side by side and unified switch and the picture modes are now radio buttons with labels, and rules on `:checked` with sibling selectors; nothing needs script.
- **The radio buttons come first,** before the header and the entries, so a checked one reaches its label and the entries as later siblings. The rules for each option are made when the page is rendered (one per state and per kind) and are part of the style, whose hash is in the policy.
- **A kind is in a selector only if it is a plain word.** The rule for a kind names it in an attribute selector, so a kind with a quote or a brace gets no filter and never reaches the style. Entries are still shown, under "Any kind".
- **Swipe and onion skin start at one half** in CSS, and the script, where it runs, adds the slider to move them.
- **JSON, YAML and HTML snapshots have their own kind** (`json`, `yaml`, `html`) instead of `text`, so the badge says how the format was read and the filter can split them.
||||||| parent of 6d6d7a1 (Run snap from a distroless container in the action, and push it on release)

## The container image of snap

- **The action runs the native binary from `ghcr.io/nullean/snap`.** Installing the dotnet tool needs a .NET SDK and, right after a release, NuGet to have indexed the new version, which it did not for several minutes after 0.26.0 and 0.27.0 (the action installed the previous release, then failed). An image pushed by the release run is there when the release is, and pulling it is one request.
- **Distroless `cc`, by digest, with the binary copied in.** The AOT binary is glibc-linked and reaches the GitHub API over TLS, so it needs glibc, OpenSSL and the CA certificates, which `distroless/cc-debian12` has, and no shell or package manager. Nothing is compiled in the Dockerfile: the context is the binaries the AOT jobs packed, taken out of the tool packages, so the image holds exactly what NuGet gets. The base is pinned by digest; bumping it is a deliberate change.
- **One image for two architectures, nothing emulated.** The Dockerfile only copies the binary of `TARGETARCH`, so `buildx` assembles the amd64 and arm64 manifests without running anything.
- **Tags follow the release:** `0.27.0`, and for a stable release `0.27`, `0` and `latest`. `@v0` of the action asks for `0`, so it follows releases like the action's own tag does; a commit pin asks for `latest`.
- **A Docker action, with the logic in `snap action`.** The action is `runs: using: docker` on the image, as `elastic/docs-builder` does, and the runner does the mounts, the user, the environment and the pull. Inputs reach the container as `INPUT_*` variables, and `snap action` turns them into `snap report` or `snap report-publish`, so what was shell in a YAML file (flags, booleans, the token, the redact lines) is C# with unit tests. The first version of this change was a composite action with a script that wrote a `docker run` wrapper, a pull fallback to the dotnet tool and a second fallback to a warning: about 80 lines of shell that nothing but a release could test properly.
- **What the simpler shape costs:** Linux runners only (Windows and macOS jobs run `snap report` themselves, or upload data for a Linux job); the image must exist and be public before the action works, and a pull the runner cannot make fails the job, where the fallback used to warn; the action pins the floating tag `0`, not the tag it is used at, so a commit-pinned `uses:` still follows releases of the image; and a path in an input is relative (`root` to the workspace, `html` and `data` to `root`), since a host path (`${{ runner.temp }}/x`) is not in the container.
- **Root in the container.** GitHub's guidance for a Docker action, because the workspace belongs to the runner's user and a fixed uid in the image could not write the report into it. The image has no shell and nothing else in it.
- **Two jobs, not one.** `container` builds and runs the image on pushes to main with read-only permissions; `container-publish` runs on a release only, in the `release` environment, and is the only job with `packages: write`. Pull requests are covered by `action-test`, which publishes a native snap, builds the same Dockerfile and starts it the way the runner starts a Docker action.
- **Not verified live** until a release pushes the image: the push itself, the multi-architecture manifest, the public pull without a login, and the runner reading `action.yml`.
