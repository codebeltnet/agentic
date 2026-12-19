#!/usr/bin/env dotnet
#:package MSBuild.StructuredLogger@2.3.269
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false
#:package System.Reflection.MetadataLoadContext@11.0.1
#:package Microsoft.CodeAnalysis.CSharp@5.13.0
#:package System.Management.Automation@7.6.11
#:include ExecutableResolver.cs
#:include GitProcess.cs
#:include PrivateCacheDirectory.cs
#:include ProgressFile.cs
#:include ProgressWriter.cs
#:include windows-owned-process.cs
#:include docfx/ApiModelDiscovery.cs
#:include docfx/AtomicFile.cs
#:include docfx/ApiNamingAndYaml.cs
#:include docfx/AssessmentQueueWriter.cs
#:include docfx/BehavioralEvidence.cs
#:include docfx/BehavioralInventory.cs
#:include docfx/BehavioralLedger.cs
#:include docfx/BuildDocfxImageScript.cs
#:include docfx/CliOptions.cs
#:include docfx/CliReport.cs
#:include docfx/CompletionEvaluator.cs
#:include docfx/ConsumerApiClassifier.cs
#:include docfx/ConsumerApiDiscovery.cs
#:include docfx/ConsumerApiInvocationAnalysis.cs
#:include docfx/ConsumerApiModels.cs
#:include docfx/DocfxConfigLayout.cs
#:include docfx/DocfxValidator.cs
#:include docfx/ExampleQualityValidation.cs
#:include docfx/GenericArityFamilies.cs
#:include docfx/MarkdownParsing.cs
#:include docfx/MsBuildProjectEvaluation.cs
#:include docfx/NamespaceAndXrefValidation.cs
#:include docfx/NoBuildApiDiscovery.cs
#:include docfx/ProcessExecution.cs
#:include docfx/ProjectInputs.cs
#:include docfx/ProjectPackets.cs
#:include docfx/PsJson.cs
#:include docfx/PsValue.cs
#:include docfx/ReferenceAssemblyResolution.cs
#:include docfx/ReportModels.cs
#:include docfx/RunActionClassification.cs
#:include docfx/RunActionDeliverables.cs
#:include docfx/RunActionDependencies.cs
#:include docfx/RunActionGeneration.cs
#:include docfx/RunActionGenerator.cs
#:include docfx/RunActionInventory.cs
#:include docfx/RunActionProcesses.cs
#:include docfx/RunActionScriptPairs.cs
#:include docfx/RunActionValidation.cs
#:include docfx/SampleValidation.cs
#:include docfx/ScopeReporting.cs
#:include docfx/ScopeResolution.cs
#:include docfx/SymbolOwnership.cs
#:include docfx/UidSelectors.cs
#:include docfx/ValidationWorkspace.cs
#:include docfx/WorkPackets.cs

using System.Globalization;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

return args.Contains(DocfxRunActionGenerator.ModeFlag)
    ? DocfxRunActionGenerator.Run(args)
    : DocfxValidator.Run(args);
