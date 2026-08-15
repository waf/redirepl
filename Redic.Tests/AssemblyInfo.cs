// Tests share one Redis database and measure process-wide allocations, so they must not overlap.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
