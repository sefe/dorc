using System.Management.Automation;
using System.Text.Json;
using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.PowerShell;
using Dorc.Runner.Logger;
using Microsoft.Extensions.Logging;
using NSubstitute;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace Dorc.PowerShell.Tests;

[TestClass]
public class PowerShellScriptRunnerTests
{
    private static ScriptGroup PrepareEvidenceContract(string evidenceDirectory, string scriptFile)
    {
        const int requestId = 10;
        const int resultId = 20;
        const string revision = "test-revision";

        Directory.CreateDirectory(evidenceDirectory);
        File.WriteAllText(
            Path.Combine(evidenceDirectory, "0.json"),
            JsonSerializer.Serialize(new PowerShellEvidence
            {
                RequestId = requestId,
                ResultId = resultId,
                ScriptOrdinal = 0,
                DefinitionRevision = revision,
                Phase = "Allocated",
                SourcePath = scriptFile
            }));

        return new ScriptGroup
        {
            DefinitionRequestId = requestId,
            DeployResultId = resultId,
            DefinitionRevision = revision,
            PowerShellEvidenceDirectory = evidenceDirectory,
            PowerShellVersionNumber = "7"
        };
    }

    [TestMethod]
    public void Run_ScriptWithWriteProgress_LogsStatusDescriptionWithoutThrowing()
    {
        // Arrange
        var mockLogger = Substitute.For<IRunnerLogger>();
        var mockFileLogger = Substitute.For<ILogger>();
        mockLogger.FileLogger.Returns(mockFileLogger);

        var workDir = Path.Combine(Path.GetTempPath(), $"ps_runner_test_{Guid.NewGuid():N}");
        var scriptFile = Path.Combine(workDir, "test_progress.ps1");
        try
        {
            var contract = PrepareEvidenceContract(Path.Combine(workDir, "evidence"), scriptFile);
            var runner = new PowerShellScriptRunner(mockLogger, contract);

            // Script that emits progress records — this caused InvalidCastException before the fix
            File.WriteAllText(scriptFile, @"
Write-Progress -Activity 'Testing' -Status 'Step 1' -PercentComplete 50
Write-Progress -Activity 'Testing' -Status '   ' -Completed
Write-Output 'Done'
");

            var scriptProperties = new Dictionary<string, VariableValue>();
            var commonProperties = new Dictionary<string, VariableValue>();

            // Act
            int result = runner.Run(string.Empty, scriptFile, scriptProperties, commonProperties);

            // Assert — should succeed (return 0) and log the progress StatusDescription specifically
            Assert.AreEqual(0, result);
            mockLogger.Received().Information("[PS] Step 1");
            mockLogger.Received().Information("[PS] Done");
            mockLogger.DidNotReceive().Information(Arg.Is<string>(s => s.Trim() == "[PS]"));
            mockLogger.DidNotReceive().Error(Arg.Any<string>());
        }
        finally
        {
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, true);
        }
    }

    [TestMethod]
    public void Run_ScriptWithAllStreams_RoutesEachStreamToExpectedLoggerMethod()
    {
        // Arrange
        var mockLogger = Substitute.For<IRunnerLogger>();
        var mockFileLogger = Substitute.For<ILogger>();
        mockLogger.FileLogger.Returns(mockFileLogger);

        var workDir = Path.Combine(Path.GetTempPath(), $"ps_runner_test_{Guid.NewGuid():N}");
        var scriptFile = Path.Combine(workDir, "test_allstreams.ps1");
        try
        {
            var contract = PrepareEvidenceContract(Path.Combine(workDir, "evidence"), scriptFile);
            var runner = new PowerShellScriptRunner(mockLogger, contract);

            File.WriteAllText(scriptFile, @"
Write-Progress -Activity 'ProgressTest' -Status 'InProgress' -PercentComplete 25
Write-Information 'InfoMessage' -InformationAction Continue
Write-Warning 'WarningMessage'
Write-Verbose -Message 'VerboseMessage' -Verbose
Write-Debug -Message 'DebugMessage' -Debug
Write-Output 'OutputMessage'
");

            var scriptProperties = new Dictionary<string, VariableValue>();
            var commonProperties = new Dictionary<string, VariableValue>();

            // Act
            int result = runner.Run(string.Empty, scriptFile, scriptProperties, commonProperties);

            // Assert
            Assert.AreEqual(0, result);
            mockLogger.Received().Information("[PS] InProgress");
            mockLogger.Received().Information("[PS] InfoMessage");
            mockLogger.Received().Information("[PS] OutputMessage");
            mockLogger.Received().Warning("[PS] WarningMessage");
            mockLogger.Received().Debug("[PS] VerboseMessage");
            mockLogger.Received().Debug("[PS] DebugMessage");
            mockLogger.DidNotReceive().Error(Arg.Any<string>());
        }
        finally
        {
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, true);
        }
    }

    [TestMethod]
    public void Powershell_Progress_DataAdded_HandlesInvalidSenderAndOutOfRangeIndex()
    {
        var mockLogger = Substitute.For<IRunnerLogger>();
        var runner = new PowerShellScriptRunner(mockLogger);
        var collection = new PSDataCollection<ProgressRecord>();

        runner.Powershell_Progress_DataAdded(null, CreateDataAddedEventArgs(0));
        runner.Powershell_Progress_DataAdded("not-a-collection", CreateDataAddedEventArgs(0));
        runner.Powershell_Progress_DataAdded(collection, CreateDataAddedEventArgs(-1));
        runner.Powershell_Progress_DataAdded(collection, CreateDataAddedEventArgs(0));

        mockLogger.DidNotReceive().Information(Arg.Any<string>());
    }

    private static DataAddedEventArgs CreateDataAddedEventArgs(int index)
    {
        return (DataAddedEventArgs)Activator.CreateInstance(
            typeof(DataAddedEventArgs),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            args: [Guid.Empty, index],
            culture: null)!;
    }
}
