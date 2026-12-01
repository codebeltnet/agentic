#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false
#:include docfx-unit/ApiDiscoveryTestSupport.cs
#:include docfx-unit/ConsumerApiTestSupport.cs
#:include docfx-unit/DocfxTestHost.cs
#:include docfx-unit/ProcessTestSupport.cs
#:include docfx-unit/RunActionTestSupport.cs
#:include docfx-unit/ScopeTestSupport.cs
#:include docfx-integration/ApiModelIntegrationTests.cs
#:include docfx-integration/ProcessIntegrationTests.cs
#:include docfx-integration/SampleCompilationIntegrationTests.cs

using System.Globalization;
using System.Reflection;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

// Controllable self-hosted child process modes for real process lifecycle integration tests.
if (args.Length >= 2 && args[0] == "--child")
{
    if (args[1] == "read-sample-build-log")
    {
        var logApp = Assembly.LoadFrom(Path.GetFullPath(args[2]));
        SampleCompilationIntegrationTests.VerifyPartialBuildLog(new DocfxTestHost(logApp), args[3], args[4]);
        return 0;
    }

    return ProcessIntegrationTests.RunChildMode(args[1..]);
}

var app = Assembly.LoadFrom(Path.GetFullPath(args[0]));
var host = new DocfxTestHost(app);

host.RunSuite("ProcessIntegration", ProcessIntegrationTests.Run);
host.RunSuite("ApiModelIntegration", ApiModelIntegrationTests.Run);
host.RunSuite("SampleCompilationIntegration", SampleCompilationIntegrationTests.Run);

Console.WriteLine($"DocFX integration tests passed ({host.Assertions} assertions across {host.Suites} suite(s)).");
return 0;
