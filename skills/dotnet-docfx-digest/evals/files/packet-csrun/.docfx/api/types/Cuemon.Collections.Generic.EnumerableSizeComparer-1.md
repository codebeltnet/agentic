---
uid: Cuemon.Collections.Generic.EnumerableSizeComparer`1
example:
- *content
---

Order teams by the number of members, smallest first.

```csharp
// Program.cs
using System;
using System.Linq;
using Cuemon.Collections.Generic;

string[][] teams = [["Ada", "Alan", "Grace"], ["Linus"], ["Barbara", "Edsger"]];
foreach (var team in teams.OrderBy(t => t, EnumerableSizeComparer<string[]>.Default))
{
    Console.WriteLine(string.Join(", ", team));
}
// Linus
// Barbara, Edsger
// Ada, Alan, Grace
```
