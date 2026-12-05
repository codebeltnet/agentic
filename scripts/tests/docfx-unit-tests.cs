#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false
#:include docfx-unit/ApiDiscoveryTestSupport.cs
#:include docfx-unit/ApiModelDiscoveryTests.cs
#:include docfx-unit/ApiNamingAndYamlTests.cs
#:include docfx-unit/BehavioralEvidenceTests.cs
#:include docfx-unit/BehavioralInventoryTests.cs
#:include docfx-unit/BehavioralLedgerTests.cs
#:include docfx-unit/CliOptionsTests.cs
#:include docfx-unit/CompletionAndAssessmentQueueTests.cs
#:include docfx-unit/DocfxTestHost.cs
#:include docfx-unit/ConsumerApiClassifierTests.cs
#:include docfx-unit/ConsumerApiDiscoveryTests.cs
#:include docfx-unit/ConsumerApiInvocationAnalysisTests.cs
#:include docfx-unit/ConsumerApiModelsTests.cs
#:include docfx-unit/ConsumerApiTestSupport.cs
#:include docfx-unit/DocfxConfigLayoutTests.cs
#:include docfx-unit/ExampleQualityValidationTests.cs
#:include docfx-unit/MarkdownParsingTests.cs
#:include docfx-unit/MsBuildProjectEvaluationTests.cs
#:include docfx-unit/NamespaceAndXrefValidationTests.cs
#:include docfx-unit/NoBuildApiDiscoveryTests.cs
#:include docfx-unit/ProcessExecutionTests.cs
#:include docfx-unit/ProcessTestSupport.cs
#:include docfx-unit/ProjectInputsTests.cs
#:include docfx-unit/ReferenceAssemblyResolutionTests.cs
#:include docfx-unit/ReportModelsTests.cs
#:include docfx-unit/RunActionClassificationTests.cs
#:include docfx-unit/RunActionDependenciesTests.cs
#:include docfx-unit/RunActionInventoryTests.cs
#:include docfx-unit/RunActionTestSupport.cs
#:include docfx-unit/SampleValidationTests.cs
#:include docfx-unit/GenericArityFamilyTests.cs
#:include docfx-unit/ProjectPacketTests.cs
#:include docfx-unit/ScopePlanTests.cs
#:include docfx-unit/ScopeReportingTests.cs
#:include docfx-unit/ScopeResolutionTests.cs
#:include docfx-unit/ScopeTestSupport.cs
#:include docfx-unit/SymbolOwnershipTests.cs
#:include docfx-unit/UidSelectorTests.cs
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

host.RunSuite("ReportModels", ReportModelsTests.Run);
host.RunSuite("CliOptions", CliOptionsTests.Run);
host.RunSuite("CompletionAndAssessmentQueue", CompletionAndAssessmentQueueTests.Run);
host.RunSuite("WorkPackets", WorkPacketTests.Run);
host.RunSuite("MarkdownParsing", MarkdownParsingTests.Run);
host.RunSuite("ApiNamingAndYaml", ApiNamingAndYamlTests.Run);
host.RunSuite("DocfxConfigLayout", DocfxConfigLayoutTests.Run);
host.RunSuite("NamespaceAndXrefValidation", NamespaceAndXrefValidationTests.Run);
host.RunSuite("ExampleQualityValidation", ExampleQualityValidationTests.Run);
host.RunSuite("BehavioralEvidence", BehavioralEvidenceTests.Run);
host.RunSuite("BehavioralInventory", BehavioralInventoryTests.Run);
host.RunSuite("BehavioralLedger", BehavioralLedgerTests.Run);
host.RunSuite("ConsumerApiModels", ConsumerApiModelsTests.Run);
host.RunSuite("ConsumerApiClassifier", ConsumerApiClassifierTests.Run);
host.RunSuite("ConsumerApiDiscovery", ConsumerApiDiscoveryTests.Run);
host.RunSuite("ConsumerApiInvocationAnalysis", ConsumerApiInvocationAnalysisTests.Run);
host.RunSuite("ProjectInputs", ProjectInputsTests.Run);
host.RunSuite("RunActionClassification", RunActionClassificationTests.Run);
host.RunSuite("RunActionDependencies", RunActionDependenciesTests.Run);
host.RunSuite("MsBuildProjectEvaluation", MsBuildProjectEvaluationTests.Run);
host.RunSuite("RunActionInventory", RunActionInventoryTests.Run);
host.RunSuite("UidSelectors", UidSelectorTests.Run);
host.RunSuite("ScopePlan", ScopePlanTests.Run);
host.RunSuite("ProjectPackets", ProjectPacketTests.Run);
host.RunSuite("ScopeResolution", ScopeResolutionTests.Run);
host.RunSuite("GenericArityFamilies", GenericArityFamilyTests.Run);
host.RunSuite("SymbolOwnership", SymbolOwnershipTests.Run);
host.RunSuite("ScopeReporting", ScopeReportingTests.Run);
host.RunSuite("ProcessExecution", ProcessExecutionTests.Run);
host.RunSuite("ReferenceAssemblyResolution", ReferenceAssemblyResolutionTests.Run);
host.RunSuite("NoBuildApiDiscovery", NoBuildApiDiscoveryTests.Run);
host.RunSuite("ApiModelDiscovery", ApiModelDiscoveryTests.Run);
host.RunSuite("SampleValidation", SampleValidationTests.Run);

Console.WriteLine($"DocFX unit tests passed ({host.Assertions} assertions across {host.Suites} suite(s)).");
return 0;
