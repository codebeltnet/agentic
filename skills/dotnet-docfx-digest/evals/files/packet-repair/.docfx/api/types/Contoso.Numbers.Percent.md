---
uid: Contoso.Numbers.Percent
example:
- *content
---

Print which share of a budget has been spent.

```csharp
// Program.cs
using System;
using System.Globalization;
using Contoso.Numbers;

var spent = Percent.Of(part: 45m, total: 120m);
Console.WriteLine(spent.ToString(CultureInfo.InvariantCulture));
// 37.5
```
