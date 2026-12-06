#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false
#:include docfx-unit/ApiDiscoveryTestSupport.cs
#:include docfx-unit/DocfxTestHost.cs
#:include docfx-unit/ConsumerApiInvocationAnalysisTests.cs
#:include docfx-unit/ConsumerApiTestSupport.cs
#:include docfx-unit/ProcessTestSupport.cs
#:include docfx-unit/RunActionInventoryTests.cs
#:include docfx-unit/RunActionTestSupport.cs
#:include docfx-unit/ScopeTestSupport.cs
#:include docfx-unit/WorkPacketTests.cs

using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

var app = Assembly.LoadFrom(Path.GetFullPath(args[0]));
var host = new DocfxTestHost(app);

host.RunSuite("WorkPackets", WorkPacketTests.Run);
host.RunSuite("ConsumerApiInvocationAnalysis", ConsumerApiInvocationAnalysisTests.Run);
host.RunSuite("RunActionInventory", RunActionInventoryTests.Run);

Console.WriteLine($"DocFX unit tests passed ({host.Assertions} assertions across {host.Suites} suite(s)).");
return 0;
