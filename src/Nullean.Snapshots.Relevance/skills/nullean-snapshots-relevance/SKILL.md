---
name: nullean-snapshots-relevance
description: >-
  Use when a .NET test should check search relevance: run judged queries against the application's own search code, fail on a gate such as
  ndcg@10 or success@3, and snapshot the per-query ranks so a real regression fails but live-index noise does not. Nullean.Snapshots.Relevance, on judy.
---

# Nullean.Snapshots.Relevance

## The calls you need

`using Nullean.Snapshots.Relevance;`, `using Nullean.Judy.Running;` and, for `[RelevanceFiles]`, `using Nullean.Snapshots.TUnit;`

```csharp
var target = new DelegateTarget("app", async (request, ct) =>
{
	var ids = await MySearch.FindAsync(request.Query, request.Size, ct);
	return new SearchOutcome([.. ids.Select(id => new Hit(id, null, null, null))], null);
});

var report = await RelevanceRun.RunAsync("relevance/docs.judgements.yaml", target);   // relative to the test project

report.Should().PassItsGates();                                  // every gate in the set that names this target
report.Should().MatchRelevanceSnapshot();                        // RelevanceDetail.Ranks by default
report.Should().MatchRelevanceSnapshot(RelevanceDetail.Hits);    // also the returned documents
```

`[RelevanceFiles]` on a test method gives one case per `*.judgements.yaml` under `relevance/`; pass the case's `Path` to `RunAsync`.

A gate names its target: `gates: {app: {success@3: 0.7}}` applies to a `DelegateTarget` called `app`.

## Gotchas

- **Noise passes, and says so.** A difference that is not a significant drop passes, writes a received file and prints a note. Run `snap review` to accept it. A drop with p < 0.05 fails.
- **Always fails:** queries added or removed, a failed search, a changed metric list, and any difference in a `Scorecard`-detail snapshot (it has no per-query data).
- **A judged page that is not in the index** scores as a miss. Give `RunOptions.Presence` (`DocPresence.For(lookup)`) to have judy mark such queries `stale` in the report.
- The request hash and error text are left out of the snapshot, since they follow the machine. Pass a `RunOptions` to `RunAsync` for depth and concurrency. Pass `labels: RelevanceLabels.Approved` to count the LLM grades a person approved in `{set}.llm.yaml` (written by `judy judge`, reviewed with `judy review`); the default is human ratings only, and approving the first label changes the snapshot header, so accept it again.
- Use the human labels only. LLM labels are judy's CLI feature (`judy judge`); this package scores what a person judged.
