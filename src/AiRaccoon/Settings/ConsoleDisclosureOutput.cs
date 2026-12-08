namespace AiRaccoon.Settings;

/// <summary>Writes disclosures to the console's error stream, where every <c>ai-raccoon:</c> line goes.</summary>
internal sealed class ConsoleDisclosureOutput : IDisclosureOutput
{
    public void WriteLine(string line) => Console.Error.WriteLine(line);
}
