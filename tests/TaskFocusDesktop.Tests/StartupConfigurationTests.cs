using System.IO;

namespace TaskFocusDesktop.Tests;

public sealed class StartupConfigurationTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void MissingConfigurationMessageDependsOnRequiredFile(bool hasBaseFile, bool hasDevelopmentFile)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            if (hasBaseFile)
                File.WriteAllText(Path.Combine(directory.FullName, "appsettings.json"), "{}");
            if (hasDevelopmentFile)
                File.WriteAllText(Path.Combine(directory.FullName, "appsettings.Development.json"), "{}");

            var message = Bootstrapper.GetMissingConfigurationMessage(directory.FullName);
            if (hasBaseFile)
                Assert.Null(message);
            else
                Assert.Equal("\"appsettings.json\" not found! Please ensure this config file (included with download) is in the same directory as the executable.", message);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
