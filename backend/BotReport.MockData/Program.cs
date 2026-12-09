using System.Globalization;
using BotReport.MockData;

// Usage: dotnet run --project BotReport.MockData -- [outputRoot] [today yyyy-MM-dd]
// Default output: ../data/searchapi-mock (relative to the backend folder).
// Account ages are relative to "today"; regenerate with a newer date to keep them realistic.
var output = args.Length > 0 ? args[0] : Path.Combine("..", "data", "searchapi-mock");
var today = args.Length > 1
    ? DateOnly.Parse(args[1], CultureInfo.InvariantCulture)
    : DateOnly.Parse(Generator.DefaultToday, CultureInfo.InvariantCulture);

var fullPath = Path.GetFullPath(output);
Generator.Generate(fullPath, today);
Console.WriteLine($"Mock SearchApi data written to {fullPath} (today = {today:yyyy-MM-dd}).");
