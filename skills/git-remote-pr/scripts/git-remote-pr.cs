#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false
#:include windows-owned-process.cs
#:include ExecutableResolver.cs
#:include GitProcess.cs
#:include ProgressFile.cs
#:include ProgressWriter.cs
#:include CommandArguments.cs
#:include PullRequestRules.cs
#:include PullRequestCollector.cs
#:include PullRequestCommands.cs

return await PullRequestApp.RunAsync(args);
