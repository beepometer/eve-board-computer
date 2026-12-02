using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Tests;

public sealed class FileLoggerProviderTests
{
    [Fact]
    public void LoggingSurvivesDeniedAppend()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var path = temp.CreateSubdirectory("app.log").FullName;
            Assert.Throws<UnauthorizedAccessException>(() => File.AppendAllText(path, "denied"));
            using var provider = new FileLoggerProvider(path);
            var logger = provider.CreateLogger("Test");

            logger.LogInformation("Dropped line");
            Directory.Delete(path);
            logger.LogInformation("Written line");

            Assert.Contains("Written line", File.ReadAllText(path));
        }
        finally { temp.Delete(recursive: true); }
    }
}
