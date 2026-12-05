---
uid: Contoso.Schedule.RetryPlan
example:
- *content
---

Print how long to wait before each of three retries. The waiting time doubles every time.

```csharp
// Program.cs
using System;
using Contoso.Schedule;

var delays = new RetryPlan(TimeSpan.FromSeconds(2)).Delays(3);
for (var retry = 0; retry < delays.Count; retry++)
{
    Console.WriteLine($"Retry {retry + 1}: {delays[0].TotalSeconds} s");
}
// Retry 1: 2 s
// Retry 2: 4 s
// Retry 3: 8 s
```
