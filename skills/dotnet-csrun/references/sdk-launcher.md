# SDK launcher

Replace the leading `dnx` of each CLI command this skill documents with the SDK launcher, which finds the newest SDK inside that same call: Bash `dotnet exec "$(dotnet --list-sdks | sed -nE '$s/^([^ ]+) \[(.*)\][[:space:]]*$/\2\/\1/p')/dotnet.dll" dnx` or PowerShell `dotnet exec "$(@(dotnet --list-sdks)[-1] -replace '^(\S+) \[(.+)\]$','$2/$1')/dotnet.dll" dnx`. Keep native `dnx` only where it already succeeded in this shell, outside Windows. Keep the working directory and arguments, and never retry a failed call unchanged.
