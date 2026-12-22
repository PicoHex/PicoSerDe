# AGENTS.md

Orientation for agents (and humans) working in this repository. Keep it short and factual, and **add to it
when you learn something the hard way**. Process ledgers under `.superpowers/` are gitignored
(`.gitignore:415`), so they never leave this machine: anything that must outlive the workspace belongs in a
tracked doc or a commit message instead.

## Build & test

- Solution build, and the bar is **0 warning / 0 error**: `mkdir -p ./artifacts/nupkg`, then
  `dotnet build PicoSerDe.slnx -c Debug -m:1`. The `mkdir` is not optional — `NuGet.config:6` lists
  `artifacts/nupkg/` as a local source, so a fresh checkout fails restore with nine `NU1301 ... doesn't exist`
  errors before it builds anything (CI does the same `mkdir` at `.github/workflows/ci.yml:47-49`). `-m:1` is
  deliberate: one project graph at a time keeps the incremental generator's output readable and the warning
  count honest.
- `dotnet test PicoSerDe.slnx -c Debug --no-progress` is the convenient shape, but **CI does not use it**: TUnit
  on Microsoft.Testing.Platform shows flaky discovery in this repo, so each test project is executed directly —
  `dotnet run --project <proj>.csproj -c Release --no-build -p:PublishAot=false`
  (`.github/workflows/ci.yml:51-55`). When a local run reports fewer tests than CI, that is the form to use.
- Runner arguments go **after** `--`: `... -- --treenode-filter '/*/*/Name'`.
- Release dry run: `pwsh -NoProfile -File scripts/release.ps1 -DryRun` — prints `API changed` and
  `next version`, writes nothing and tags nothing (`scripts/release.ps1:309-316`).

- **.NET 11 runtime async is ON** (`<Features>runtime-async=on</Features>` in `Directory.Build.props`, adopted
  v2026.20.1): the CLR/JIT does suspend/resume instead of a compiler-generated async state machine. Measured
  then: own libs −4.2% bytes, state machines Core 4→0 / Jetson 4→2, perf within noise. Two things bite:
  **(1)** a csproj that sets `<Features>…</Features>` outright overrides `Directory.Build.props` (evaluated
  first) — three test projects did, so they now append to `$(Features)`; **(2)** an incremental build does
  not notice a `Features` change, so when toggling it use `--no-incremental` or you measure the old mode.
  **`async IAsyncEnumerable` iterators stay state machines** — runtime async does not cover them.

## Format capability rule (iron rule)

**Never support a construct the wire format itself cannot express, and never simulate one with an encoding
trick.** No synthesised wrapper keys, no private extensions to a format's grammar, and no encoding that changes
what a document IS. A shape the format cannot hold is **dropped during extraction and reported** (`PICOSERDE003` /
`PICOSERDE004`, `Warning`, `Location.None`, so `#pragma` cannot silence it) — the drop shows up in the build log
instead of surfacing later as a mysteriously empty property (`README.md:494-501`, `:511-514`).

**What "the format" MEANS — the arbiter, in order.** Every capability claim (⛔ vs ⏸, a matrix cell, a
sentence in a README) is settled by the first arbiter that exists for that format, and by that one alone.

1. **The specification, when the format has one.** JSON (RFC 8259 / ECMA-404), MessagePack (the msgpack
   spec), TOML (TOML 1.0), YAML (YAML 1.2). The standard text answers, demonstrated through a *conforming
   implementation* — `tomllib` for TOML, PyYAML for YAML. A shape the spec defines and that implementation
   round-trips is representable; one the spec does not define is not, and no local ingenuity changes that.
2. **The de-facto standard, when the format has no specification** — INI: no RFC, no ISO, no owning body.
   Its arbiter is what the widespread implementations do **together**: the Windows `kernel32` profile API
   (`GetPrivateProfileString`), Python `configparser`, and `git config`. **A construct only some of them
   carry is not part of the format** — it is one implementation's extension, and emitting it means
   simulating a construct the format does not have, which this rule forbids.

**Every claim names its arbiter.** A ⛔/⏸ verdict, a matrix cell or a README sentence is incomplete
until it says which arbiter answered: the clause (§Keys, RFC 8259 §7, …) or the implementations that
were measured, by name. A claim with neither is the shape this rule exists to stop - it reads as a
format fact while resting on our own habit, and the next reader cannot check it. If no clause and no
measurement is available, say that too: "nobody has shown this" is an answer, and it is not ⛔.

**The arbiter is never us.** "We could emit it" is not evidence: the question is whether the *format*
carries the meaning, and the test is another party's reader, not our writer. Measured for INI
(2026-11-06): all three implementations give back `[V]` as a key→value mapping and a comma-joined value as
**one string**; none turns `[Rows.0]`/`[Rows.1]` into a list (all three hand back two opaque section
names), and none has a value-level null (values are strings). So INI carries a nested object only as a
*member-level section*, a flat list only as a comma string at the value level, and no nesting at all.

**The value-level exception — where "an encoding trick" is NOT meant.** A single-layer shape may be packed
into ONE opaque value the format already carries (INI `V = 1,2,3` for `List<int>`; `\,` and `\\` escaping for
`List<string>`). That is not simulating a construct the format lacks, because the format carries the value
faithfully and **an independent reader returns exactly the text we wrote without knowing anything about us**. It
is permitted only while all four hold:

1. the format's **own value slot** carries it — no new syntax, no new document structure;
2. an independent reader recovers the **exact text**, with no knowledge of our types (measured, not assumed);
3. the encoding is **lossless and reversible**, with a round-trip test pinning the awkward cases (`"a,b"`,
   `"c\\d"` — `PicoIni/tests/PicoIni.Tests/ListPropertyRoundTripTests.StringList_WithEscapedComma_RoundTrips`);
4. it is **one layer** — a flat list of scalars. Packing a *nested* shape into a value is the forbidden kind:
   the reader would have to parse a grammar we invented.

**The line is not "does it need a convention".** Both camps need one. The line is **what the convention
reinterprets**: a value-level encoding reinterprets ONE VALUE, which the format already treats as opaque text;
a structural convention reinterprets the DOCUMENT — `[Rows.0]` makes a section name mean "element 0 of member
`Rows`", so a reader cannot even see one logical object without learning us. The first keeps the wire honest;
the second invents a grammar. That is why `V = 1,2,3` is ✅ and `[Rows.0]` is ⛔.

1. **⛔ is terminal: either the format cannot hold the shape, or the type cannot be instantiated at all.**
   `FormatCapabilities.ImpossibleMarker` (`shared/Gen/FormatCapabilities.cs:192`); the diagnostic title is *this format cannot hold a type cycle*
   (`shared/Gen/GenInfrastructure.cs:472-474`, id `PICOSERDE003`) — a type with no instance (abstract, a static class, no accessible parameterless
   ctor, `DropVerdict.TypeUnconstructible`) is ⛔ on the same grounds. No generator change can help: a different format or a different type.
2. **⏸ is our debt, and it is reopenable.** `FormatCapabilities.DeferredMarker`
   (`shared/Gen/FormatCapabilities.cs:200`); the title is *not implemented yet (this format can hold a
   cycle)* (`shared/Gen/GenInfrastructure.cs:487-489`). It must not blame the format and must not send the
   reader off to change a type that is perfectly expressible.
3. **Calling a debt a "format limit" is wrong, and calling a format limit a debt is wrong too.** The two
   verdicts live in one place on purpose — no other file in `shared/Gen` may spell ⛔ or ⏸
   (`VerdictMarkerGuardTests.Capability_glyphs_are_spelled_only_in_the_capability_model`). Code that needs the
   answer asks the facts table, it does not write a sentence: `AnonCollectionIsFormatFact` derives the verdict
   from `CanRepresent` so "our progress must never be written as a format fact"
   (`FormatCapabilities.cs:333-345`).
4. **The `Format limits` matrix is the one authority.** `README.md:514-520` plus footnotes ¹²³
   (`:534`, `:539`, `:545`) is the fact source for "can this format express this shape". A README, a sub-README or a
   **skill** that contradicts a cell is the thing that is wrong — never edit the matrix to match prose. The
   matrix is itself pinned to the code: `MatrixCells` uses the **terminal** effects, so a shape that is
   currently dropped as a debt still reads ✅ there, and `FormatCapabilitiesTests
   .Matrix_cells_are_the_spec_section6_terminal_matrix` fails the moment the two disagree
   (`FormatCapabilities.cs:353-378`).
5. **The reverse duty: if the format can express it and the framework cannot, that is a debt and it must be
   registered** (a `reopen:` pointer in the message, a ❌-free cell in the matrix) — not dressed up as a format
   fact. YAML writes the `null` literal, so "YAML drops a nullable leaf" was never a limit; it was a stale
   claim that outlived the writer's `WriteNull` in three places of `PicoYaml/README.md` (`59537c1`) while the
   root README's cell and footnote ² said otherwise (`YamlNullLiteralTests`,
   `YamlNestedListDiagnosticTests.Yaml_NestedNullableElementMember_IsEmittedWithTheNullBranch`,
   `NestedNullableElementTests.cs:85`, matrix footnote ² at `README.md:528-532`).
6. **"This is how it is" is only allowed about the format standard.** A sentence that is true because *we*
   chose it — a fusion, a shortcut, a shape we happen to emit — is a ⏸ debt or an ordinary design choice,
   never a format fact; item 3 fixes where a verdict may be written, this fixes which verdict a sentence is.
   One question decides it: **would a conforming encoder or decoder of this format have to do the same?** If
   not, *we* did it. Today's instance: `- name: x` in a sequence is a block mapping in the YAML grammar, so a
   conforming token stream owes `ObjectStart`/`PropertyName`/value, yet we emit a bare `String("name: x")`
   (`YamlReader.cs:1069-1079`, pinned in `YamlSequenceTokenKindTests`) ⇒ our fusion, ⏸, not "contract-legal".

## Capability rule (AOT) — emit what a type is USED for

**A source generator may only emit the code a type actually needs.** The shape a type happens to have is not
a reason to emit an emitter nobody calls: the streaming reader was 59% of the generated text (96 of 134 lines
per type) and 43,537 B of a probe's 566,474 B of native MethodCode, for every type whose shape allowed it,
while a downstream 189-type domain called `DeserializeFromStreamAsync` **zero** times. Emitted-but-dead code is
paid for by every consumer (AOT size) and by nobody's benefit.

- **The capability is recorded from the CALL SITE**, not from the type's shape — one list decides both
  (`GenInfrastructure.CapabilityOf`, which `IsCandidate` also reads, so the two cannot drift).
- **`[PicoSerializable]` (the base attribute) means ALL capabilities** — that is what it has always meant and a
  consumer who wrote it cannot lose a serializer to a version bump. A **subclass narrows** to the one it exists
  for (`[PicoSerializableStreaming]`). A named argument was rejected: a bool needs a default of `false`, which
  would turn "all" into "carefully chosen" the moment the property exists.
- **Two sources that disagree take the UNION and are REPORTED** (`PICOSERDE009`) — a type with no streaming
  reader throws *No streaming deserializer registered* at run time, which is the failure the union prevents; the
  report keeps a stale declaration from being found in production.
- **The capability cannot ride on the usage-driven `TypeInfo`**: that pipeline returns null for a type it cannot
  build, and an abstract polymorphic base is one (`DeserializeFromStreamAsync<PolyNode>` is a real call site
  that lost its claim that way). It has its own provider, keyed by fully-qualified name; streaming propagates
  DOWN a hierarchy because a streamed base streams its derived types through the poly reader.
- **JSON is the exception, and the numbers say why**: its `Deserialize` for a class type IS the streaming chain
  (a thin wrapper), so cropping streaming routes the type to the non-streaming emitter the ctor/value path
  already uses — the code moves rather than disappears (−1,941 B over 20 DTOs). The other four formats emit a
  genuinely separate streaming reader (yaml −1,244, ini −1,209, msgpack −1,657 B, streaming → 0).
- **When a test reads an emitter that is now capability-gated, the test's source must ask for it**
  (`DeserializeFromStreamAsync<T>`), or the assertion fails with *Sequence contains no matching element* —
  not with a wrong shape. Seven tests were red for exactly that reason; each one was the old shape rule.

## Working rules

- **A test must not encode the environment it happens to run in.** This machine is UTC+8 (`China Standard
  Time`); CI runs on UTC and reports the invariant culture (`LANG=C.UTF-8`, `b0985d1`) ⇒ **local green is not CI
  green**. Pin an oracle, not an answer:
  `DateTime_MaxValue_WithAnOffset_IsStillAnError` locked a UTC+8-only answer and was red on every UTC runner
  since 2026-10-29 — it is now `..._AgreesWithTheReferenceParser`, and the must-fail half moved to a payload
  that overflows in *every* zone (`68549df`; `JsonScalarReadFastPathTests.cs:216` under
  `PicoJetson/tests/PicoJetson.Integration.Tests`). The same class of pin cost a second test its green
  (`b056c09`).
- **Numbers in protocol text and docs never go through the ambient culture** — and `InvariantCulture` is not
  automatically the answer (`PercentPositivePattern 0` prints `12 %`, which is what the Linux leg produced).
  Every figure in `shared/BenchProtocol.cs` goes through one `FormatNumber` over a declared `NumberFormatInfo`
  (`BenchProtocol.cs:835`, `b0985d1`, `tests/PicoBench.Protocol.Tests/ProtocolCultureTests.cs`).
- **Check links mechanically, and make the label match the target.** Resolve `file#anchor` against the target's
  headings; a label that says "the root README's section" while pointing into `docs/` is worse than a dead
  link — that was eight dead anchors (`00cafab`) plus eight labels that named a destination they did not
  point at (`4afebde`).
- **One fact written in several places is edited in all of them in one commit** (root README, sub-README,
  skill). The stale YAML-null sentence above was a 26-line rewrite of one file with two neighbouring bullets
  saying the same thing (`59537c1`); the eight stale labels cost eight edits (`4afebde`).
- **A number in a doc must be traceable to the archive it came from**, and recomputed by script before it is
  published. The per-scenario tables live in `docs/perf/measurement.md`; when the sixteen README rows that
  carried an em dash were filled, each multiplier was recomputed as pair ÷ pair rather than carried over
  (`b31b305`).
- **Verdict glyphs, diagnostics and capability answers have exactly one home** — extend the model, not a
  message (`VerdictMarkerGuardTests`).

## Evidence (a baseline is a gate, not a proof)

**A byte-identical baseline proves only the shapes its corpus covers**, and that is the whole rule: the corpus
decides which branches of the changed code the gate can even reach, so a branch it never enters comes back
green because it was not looked at, not because it was looked at and found equal. A pass is a *gate* — "nothing
the corpus shows has changed", never "nothing has changed". Cite it **with its coverage** (these branches are
exercised, these are not); a bare "96 baseline files … hash for hash" is an unproven claim wearing a proof's
clothes.

1. **The counter-example this section exists for.** `60e090a` collapsed twenty-eight hand-written attribute
   lookups — INI 8, JSON 5, TOML 5, YAML 5 (twenty-three across those four) plus five inline copies in
   MessagePack — into one `shared/Gen/AttributeLookup.cs`, and cited as its evidence
   "the generated output is byte-identical: 96 baseline files … hash for hash". The corpus those files come
   from (`tests/FormatCapabilities.Probe/generated-baseline/`) is **deliberately attribute-free** —
   `tests/FormatCapabilities.Probe/Models.cs:15-19` says why ("The models are deliberately plain POCOs …
   Adding an attribute here would multiply the emitted code by five"), and the receipt is one command:
   `grep -c '^\s*\[' tests/FormatCapabilities.Probe/Models.cs` → `0`. So every replaced lookup
   (`GetIniDateTimeFormat`, `GetJsonPropertyName`, `GetTomlConverter`, `GetYamlConverter`, `GetMsgPackKey`, …)
   returned null for every one of the probe's 216 symbols: the gate exercised those lookups' **negative path
   and nothing else**. The merge was still safe, but not for the reason it gave — the proof was a differential
   harness kept outside the tree (1200 comparisons over three corpora, plus four mutants that each turned it
   red).
2. **When a change lands on a path the corpus never enters, the baseline is empty there — add evidence of
   another kind, and name it.** A differential comparison, a targeted unit test, a mutant that proves the
   harness can go red. Then put the gap in the commit message, in these words or their equivalent: "the
   baseline cannot see this; the evidence is X". A green gate with no coverage behind it is worse than no
   gate, because the next reader believes it.
3. **A blind spot gets written down where the next reader runs into it.** `Models.cs:15-19` is why the probe
   corpus is narrow; `docs/fused-emission-registry.md` is the same lesson for "implemented, never called" and
   `FusedMemberEmissionGuardTests` keeps that register honest. This rule is that register's cousin — both turn
   an invisible gap into a line somebody has to read. Nothing in the tree re-hashes `generated-baseline/`
   against a stored manifest either, so before/after sha256 is a *manual* step: it can be blind and silent at
   the same time.

## Ablation (how to find the fences nobody is watching)

**Two traps before you start.** The baseline gate rebuilds `tests/FormatCapabilities.Probe` with a nested
`dotnet build`, so in a worktree where that project has not been restored it fails with
`CS0006 ... net11.0/ref/...dll could not be found`. That is not a regression - exclude it and say so.
**This tree is single-targeted (`net11.0`) since `a2387fd`, released as `v2026.18.0`** — `net10.0` assets
are gone, so `-f net10.0` fails outright. A worktree created before that commit still carries the old
multi-targeted projects;
`-f net11.0` pins the leg you mean there and is harmless now (single-targeted projects ignore the flag).
**Do not re-add a second target to "keep compatibility"**: the old pair was identical by construction
(`grep -rn "NET11_0_OR_GREATER|#if NET" src/` was empty), so it bought a caller nothing and cost a second
assembly per package.

A green suite says the tests pass, not that they would fail. An **ablation** answers the second question:
break one protection at a time and see whether anything goes red. Red means the protection is pinned;
**green means nobody is watching**, and that is a defect in the fence rather than in the code.

Two waves have run (2026-11). The first covered the JSON core, the generators, the four other formats, the
test infrastructure and `PicoSerDe.Core`: **58 mutations, 40 red, 18 holes**. The second covers MsgPack's
core and the TOML/INI/YAML readers.

**Method, and the three ways it lies to you:**

1. **Run the whole test project, never a filtered class.** The first JSON mutation was run against the
   obviously-related class and came back 13/13 green - nearly recorded as a hole. The full unit run failed
   six classes. **The tests that watch a protection are usually not the ones named after it.**
2. **Rebuild after every mutation, and revert with a backup copy.** `dotnet test --no-build` keeps the
   mutated binary alive, so a "reverted" run is still measuring the mutation; and `git checkout -- <file>`
   throws away the work you were in the middle of, not just the mutation.
3. **A hole needs a proposed assertion, not a shrug.** "No test covers it" is not a finding; "this test
   should assert the emitted document contains `"Count":0`" is. Round-trip tests are structurally blind to
   a dropped default value - the reader leaves the member at `default`, which is what was dropped.

**A hole is closed by a test that goes red under the original mutation.** Prove it by re-applying the
mutation after writing the test; if it stays green, the test is watching something else.

**A mutation of working code is not a defect.** One ablation item was briefed as a YAML writer bug and was
not: the mutation had broken working code. Verify the behaviour on a clean tree before writing either a
test or a fix, or the "fix" moves bytes nobody needed moved.

## Releasing

- `pwsh -NoProfile -File scripts/release.ps1 -DryRun` first; read `API changed` / `next version` before touching
  anything. `-Push` refreshes the `api/` baselines and commits the refresh, then tags and pushes.
- **A baseline holds the surface of the LAST RELEASE** (`scripts/release.ps1:15-17`), so a mid-cycle refresh
  hides a public-API change from the version rule. Refresh it in the release commit, not before.
- **Clean up `.worktrees/` before releasing.** The packable-project scan sweeps the tree, and a leftover
  worktree — a second copy carrying the same `PackageId` — aborted releases with *duplicate PackageId across
  packable projects* until `b55c14f` made the scan skip `.worktrees/`, `.superpowers/`, `artifacts/` and every
  dot-prefixed directory (`scripts/release.ps1:136-158`; `b55c14f` added the block at `:113-122` of that time,
  and it has since moved down the file). That exclusion is a safety net, not a licence.
- **Publishing authenticates over OIDC, not a stored key** (the `publish` job in `release.yml`). The job
  carries `id-token: write`, and `NuGet/login@v1` (`id: login`) trades a GitHub OIDC token for a **1-hour**
  API key that `dotnet nuget push` reads from `steps.login.outputs.NUGET_API_KEY`; `secrets.NUGET_API_KEY`
  is gone — the v2026.12.0 attempt is what expired (`403 The specified API key has expired`). Two things
  follow. The login step has to stay **immediately before** the push: one OIDC token buys exactly one key,
  and that key dies in an hour. And nuget.org must carry a matching **trusted publishing policy** —
  Repository Owner `PicoHex`, Repository `PicoSerDe`, Workflow File `release.yml` (**file name only**, never
  the `.github/workflows/` path), Environment `release` (this job sets `environment: release`). The one
  secret left is `NUGET_USER`: the nuget.org **profile name**, not the email address.
- **Docs and skills ship in the release commit.** The gate is the `verify` job in `release.yml`
  (`.github/workflows/release.yml:37`): restore, Release build, and all ten test projects, on `ubuntu-latest`.
  `pack` waits on it (`jobs.pack.needs: verify`, `release.yml:76`) and `publish` on `pack`
  (`release.yml:180`), so a red test is a failed release rather than a published one — v2026.11.0 went out
  while CI had been red for three days, which is what this job exists to stop.
- **The tag is still the wrong place to discover a first failure, so keep the manual check as the first of the
  two gates.** `verify` is one platform and build+tests only; the five-platform matrix, `aot-validation` and
  `benchmark-aot` are CI's job. Before tagging: `main` green in the full CI run
  (`gh run list --workflow=ci.yml --limit 1` → `completed / success` for the commit you are tagging), and the
  API diff walked (`-DryRun`). Note the script's own header still describes the pre-gate workflow — *"There is
  no test job and no dependency on the CI workflow"* (`scripts/release.ps1:30-41`); the file is what counts. The
  skills (`picohex-*`) live outside this repository: nothing here fails when one goes stale, which is why
  `picohex-release`'s step 4 makes them part of the release.

## Environment quirks (this developer machine)

- `.worktrees/` and `.superpowers/` are gitignored (`.gitignore:415`, `:423`): a lane's files are invisible to
  `git status` in the main checkout, so check the right tree before believing a clean status.
- **After a dependency switch or version bump, an odd build or publish is stale artifacts until a clean
  re-run says otherwise.** Two independent reports: `--no-incremental` is the only build that measures the
  tree (an incremental one reported `0 Warning(s)` for a tree that had 150), and an AOT publish gate emitted
  a phantom `IL2026` because the publish directory keeps the previous run's output when a dependency changed
  but nothing cleaned it - two clean re-runs gave `IL=0`. A warning that survives two clean rebuilds is a
  warning; one that does not was the previous build's. CI is immune by construction (fresh checkout per job),
  which is exactly why it costs time: the environment cannot reproduce what a colleague sees.
- **A package that 404s just after a release may be an index lag, not a failed publish.** This network
  resolves `api.nuget.org` through a mirror whose version index trails the CDN, so `nearest version` can
  equal the previous release while `www.nuget.org/...` still 404s - which is why every release here ends
  with ten minutes of polling for the pages to turn 200. Two commands settle it: the CDN body is the truth
  (`curl -o /dev/null -w '%{http_code}' https://globalcdn.nuget.org/packages/<id>.<ver>.nupkg` -> 200 means
  published), and the index is the suspect (`.../v3-flatcontainer/<id>/index.json`). Clearing the http cache
  or switching sources does not help: the redirect happens below NuGet. **The CDN lags too, for a few
  minutes**: after the `v2026.18.3` push both the pages and `globalcdn` answered 404 at T+0 while the
  publish job had already logged `Your package was pushed` eleven times, and both turned 200 by T+5min -
  so "the CDN is the truth" means once it has replicated, and the publish job's own log is the faster
  answer to *did the push happen*. Reported independently by two
  downstream repositories (2026-12-09) after each hit the same wall restoring a fresh patch.
- PowerShell 7 (`pwsh`) runs `scripts/*.ps1`; `dotnet` is 10.0.x (`global.json`), and the tool manifest is
  `dotnet-tools.json` (`dotnet tool restore` once per clone).
