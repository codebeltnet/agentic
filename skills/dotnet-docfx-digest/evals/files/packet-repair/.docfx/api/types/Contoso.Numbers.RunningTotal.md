---
uid: Contoso.Numbers.RunningTotal
example:
- *content
---

Add three invoice amounts and print the final total.

```csharp
// Program.cs
using System;
using Contoso.Numbers;

var total = new RunningTotal();
total.Add(10m);
total.Add(20m);
Console.WriteLine($"Total: {total.Current}");
total.Add(30m);
// Total: 60
```
