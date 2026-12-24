using System.Text;
using Omega.Experiments;

var report = ExperimentRunner.RunAllCombinations();
var root = FindSolutionRoot();
var resultPath = Path.Combine(root, "docs", "bottleneck.csv");
File.WriteAllText(resultPath, report.Csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
Console.WriteLine(ExperimentRunner.FormatTable(report.Rows));
Console.WriteLine($"Results written to {resultPath}");

static string FindSolutionRoot()
{
    for (var directory = new DirectoryInfo(Directory.GetCurrentDirectory());
         directory is not null;
         directory = directory.Parent)
    {
        if (File.Exists(Path.Combine(directory.FullName, "Omega.slnx")))
        {
            return directory.FullName;
        }
    }

    throw new DirectoryNotFoundException("Could not locate Omega.slnx from the current directory.");
}
