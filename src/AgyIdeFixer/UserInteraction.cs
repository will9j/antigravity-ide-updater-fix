namespace AgyIdeFixer;

internal interface IUserInteraction
{
    bool CanPrompt { get; }
    string? ReadLine(string prompt);
}

internal sealed class ConsoleUserInteraction : IUserInteraction
{
    public bool CanPrompt => !Console.IsInputRedirected;
    public string? ReadLine(string prompt)
    {
        Console.Write(prompt);
        return Console.ReadLine();
    }
}
