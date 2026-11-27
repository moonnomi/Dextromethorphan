namespace Dextromethorphan.Tests;

// Parallel first use can deadlock WPF's shared BAML loader and control initializers.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WpfTestCollection
{
    public const string Name = "WPF resources and controls";
}
