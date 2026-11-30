using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Xunit;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
///     Runs the .NET CLI and the repository's pinned <c>dotnet-ef</c> tool against a temporary consumer project, for
///     tests that exercise the design-time workflow end to end.
/// </summary>
internal static class DesignTimeWorkflow
{
    public static readonly string EFCoreVersion = BuildMetadata("EFCoreVersion");
    public static readonly string TargetFramework = BuildMetadata("TestTargetFramework");

    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(20);

    private const string ToolRestoreHint = "Run 'scripts/restore-tools.sh' from the repository root before running this test.";

    private static string BuildMetadata(string key)
        => typeof(DesignTimeWorkflow).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == key).Value!;

    public static string ToolDirectory(string repositoryRoot)
        => TargetFramework == "net11.0" ? Path.Combine(repositoryRoot, ".config", "ef11") : repositoryRoot;

    public static string FindProviderProject()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var project = Path.Combine(
                directory.FullName,
                "src",
                "DuckDB.EFCoreProvider",
                "DuckDB.EFCoreProvider.csproj");
            if (File.Exists(project))
            {
                return project;
            }
        }

        throw new InvalidOperationException("Could not locate the provider project from the functional-test output directory.");
    }

    public static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, ".config", "dotnet-tools.json")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException(
            "Could not locate the repository tool manifest from the functional-test output directory.");
    }

    /// <summary>A consumer executable referencing the provider project and the matching EF Core design package.</summary>
    public static string CreateProjectFile(string providerProject, string additionalProperties = "")
        => $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>{TargetFramework}</TargetFramework>
                <RuntimeIdentifier>{RuntimeInformation.RuntimeIdentifier}</RuntimeIdentifier>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>{additionalProperties}
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="{providerProject.Replace("&", "&amp;")}" />
                <PackageReference Include="Microsoft.EntityFrameworkCore.Design" Version="{EFCoreVersion}">
                  <PrivateAssets>all</PrivateAssets>
                </PackageReference>
              </ItemGroup>
            </Project>
            """;

    /// <summary>Checks that the pinned tool matches the EF Core version the tests build against.</summary>
    public static void VerifyToolVersion(string repositoryRoot)
    {
        var toolVersion = RunDotnet(
            ToolDirectory(repositoryRoot),
            ["tool", "run", "dotnet-ef", "--", "--version"],
            environment: null,
            failureHint: ToolRestoreHint);
        Assert.Contains(EFCoreVersion, toolVersion, StringComparison.Ordinal);
    }

    public static void RunEf(
        string repositoryRoot,
        string project,
        params string[] arguments)
        => RunEf(repositoryRoot, project, arguments, environment: null);

    public static void RunEf(
        string repositoryRoot,
        string project,
        string[] arguments,
        (string Name, string Value)? environment)
    {
        var commandArguments = arguments.ToList();
        commandArguments.Add("--project");
        commandArguments.Add(project);
        commandArguments.Add("--startup-project");
        commandArguments.Add(project);

        RunDotnet(
            ToolDirectory(repositoryRoot),
            ["tool", "run", "dotnet-ef", "--", .. commandArguments],
            environment,
            ToolRestoreHint);
    }

    public static string RunDotnet(
        string workingDirectory,
        params string[] arguments)
        => RunDotnet(workingDirectory, arguments, environment: null);

    public static string RunDotnet(
        string workingDirectory,
        string[] arguments,
        (string Name, string Value)? environment,
        string? failureHint = null)
        => Run("dotnet", workingDirectory, arguments, environment, failureHint);

    /// <summary>Runs a process to completion and fails the test with its output if it exits unsuccessfully.</summary>
    public static string Run(
        string fileName,
        string workingDirectory,
        string[] arguments,
        (string Name, string Value)? environment = null,
        string? failureHint = null)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            }
        };
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        // Preview SDK build servers may retain redirected stdout after the CLI exits, leaving
        // ReadToEndAsync waiting indefinitely. Each temporary consumer owns its build process.
        process.StartInfo.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        process.StartInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        if (fileName == "dotnet" && arguments[0] is "build" or "publish")
        {
            process.StartInfo.ArgumentList.Add("--disable-build-servers");
        }

        if (environment is { } variable)
        {
            process.StartInfo.Environment[variable.Name] = variable.Value;
        }

        process.Start();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();

        // A hung build, NativeAOT compile or consumer would otherwise block the whole test run.
        var exited = process.WaitForExit(ProcessTimeout);
        if (!exited)
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
        }

        var text = output.GetAwaiter().GetResult() + Environment.NewLine + error.GetAwaiter().GetResult();

        Assert.True(
            exited,
            $"{fileName} {string.Join(" ", arguments)} did not exit within {ProcessTimeout}.{Environment.NewLine}{text}");
        Assert.True(
            process.ExitCode == 0,
            $"{fileName} {string.Join(" ", arguments)} failed with exit code {process.ExitCode}.{Environment.NewLine}{text}"
            + (failureHint is null ? string.Empty : Environment.NewLine + failureHint));
        return text;
    }
}