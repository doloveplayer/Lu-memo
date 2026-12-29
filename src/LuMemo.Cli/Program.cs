using System.Text;

namespace LuMemo.Cli;

internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        return CliRunner.Execute(args, Console.Out, Console.Error);
    }
}
