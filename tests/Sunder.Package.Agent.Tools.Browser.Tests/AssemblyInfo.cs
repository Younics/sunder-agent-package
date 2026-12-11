using Xunit;

// Each desktop fixture owns a Chromium process. Keep cold starts from
// competing with one another on the same runner.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
