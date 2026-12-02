---
uid: Contoso.Numbers.Limit
example:
- *content
---

Keep a requested page size between 1 and 100.

```csharp
// Program.cs
using System;
using Contoso.Numbers;

foreach (var requested in new[] { 0, 25, 500 })
{
    var size = Limit.Between(requested, 1, 100);
    Console.WriteLine($"{requested} -> {size}");
}
// 0 -> 1
// 25 -> 25
// 500 -> 100
```
