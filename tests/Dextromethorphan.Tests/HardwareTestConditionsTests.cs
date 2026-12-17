using System.Reflection;

namespace Dextromethorphan.Tests;

public sealed class HardwareTestConditionsTests
{
    [Theory]
    [InlineData(null, true, false)]
    [InlineData("", true, false)]
    [InlineData("0", true, false)]
    [InlineData("true", true, false)]
    [InlineData("1", false, false)]
    [InlineData("1", true, true)]
    public void OptInFlagRequiresWindowsAndExactOneValue(
        string? value,
        bool isWindows,
        bool expected)
    {
        Assert.Equal(expected, HardwareTestConditions.IsOptInEnabled(value, isWindows));
    }

    [Fact]
    public void EveryAudioHardwareTestUsesXunitConditionalSkip()
    {
        var hardwareMethods = typeof(HardwareTestConditions).Assembly
            .GetTypes()
            .SelectMany(type => type.GetMethods(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
            .Where(method => method.GetCustomAttributes<TraitAttribute>()
                .Any(trait =>
                    string.Equals(trait.Name, "Category", StringComparison.Ordinal)
                    && string.Equals(trait.Value, "AudioHardware", StringComparison.Ordinal)))
            .ToArray();

        Assert.NotEmpty(hardwareMethods);
        Assert.All(hardwareMethods, method =>
        {
            var fact = method.GetCustomAttribute<FactAttribute>();
            Assert.NotNull(fact);
            Assert.False(string.IsNullOrWhiteSpace(fact.Skip));
            Assert.True(
                !string.IsNullOrWhiteSpace(fact.SkipUnless)
                || !string.IsNullOrWhiteSpace(fact.SkipWhen),
                $"{method.DeclaringType?.Name}.{method.Name} must declare SkipUnless or SkipWhen.");
            Assert.NotNull(fact.SkipType);
        });
    }
}
