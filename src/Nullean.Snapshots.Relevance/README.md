# Nullean.Snapshots.Relevance

![snapshots.](https://raw.githubusercontent.com/nullean/snapshots/main/docs/images/brand/png/lockup-light.png)

Search-relevance snapshots for Nullean.Snapshots, on [judy](https://judy.nullean.net/): run a judgement set against your search code, fail on a gate, and keep the scorecard and the rank of each query's first relevant result as a snapshot. A difference that is only noise passes. A real regression fails.

[![NuGet](https://img.shields.io/nuget/v/Nullean.Snapshots.Relevance?style=flat-square)](https://www.nuget.org/packages/Nullean.Snapshots.Relevance)

## Install

```sh
dotnet add package Nullean.Snapshots.Relevance
```

## Quick start

```csharp
using AwesomeAssertions;
using Nullean.Judy.Running;
using Nullean.Snapshots.Relevance;
using Nullean.Snapshots.TUnit;                         // [RelevanceFiles]

public class SearchRelevanceTests
{
	[Test]
	[RelevanceFiles]                                    // one case per relevance/*.judgements.yaml
	public async Task Holds(SnapshotFile file)
	{
		var target = new DelegateTarget("app", async (request, ct) =>
		{
			var ids = await MySearch.FindAsync(request.Query, request.Size, ct);   // your code
			return new SearchOutcome([.. ids.Select(id => new Hit(id, null, null, null))], null);
		});

		var report = await RelevanceRun.RunAsync(file.Path, target);

		report.Should().PassItsGates();                 // the gates in the judgement set
		report.Should().MatchRelevanceSnapshot();       // .snapshots/relevance/{set}.{target}.verified.yml
	}
}
```

A judgement set says which pages answer each query, and which numbers must hold (`gates:`). See the [judy docs](https://judy.nullean.net/).

To count the grades `judy judge` wrote for results nobody rated, pass `labels: RelevanceLabels.Approved` (only the ones a person approved) or `RelevanceLabels.All` to `RunAsync`; see [relevance snapshots](https://github.com/nullean/snapshots/blob/main/docs/formats/relevance.md).

A query is one line in the snapshot, `salon chair: [2, 0.6309]`, with the positions named once by a `columns: [first, ndcg@10]` header: the rank of its first relevant result (`~` when there is none), the main metric, and `stale` or `failed` when that applies. The snapshot is compared as a tree by query: `$.results["salon chair"][0]: 2 → 5`. When it differs, the format decides:

- **Noise passes.** The assertion passes, the received file is written, and a note prints the move (`ndcg@10 0.712 → 0.698 (-0.014): 3 better, 5 worse, p = 0.31`). `snap review` accepts it.
- **A real regression fails.** The drop in the main metric is significant in judy's paired randomization test (p < 0.05).
- **A change to the set always fails.** Queries added or removed, or a failed search, must be accepted on purpose.

Documentation: <https://snapshots.nullean.net/formats/relevance/>
