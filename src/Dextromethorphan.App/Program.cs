using System.Runtime.CompilerServices;
using Dextromethorphan.Infrastructure.WordTiming;

namespace Dextromethorphan.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] arguments)
    {
        // The helper that times words is this same file. It opens no window and touches none of the player's data.
        if (arguments is [WordTimingHelper.Argument]) return WordTimingHelper.Run();
        Start();
        return Environment.ExitCode;
    }

    // Kept apart so that the helper never loads the interface.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Start() => App.Main();
}
