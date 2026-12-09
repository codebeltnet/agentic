---
uid: Contoso.Schedule.OpeningHours
example:
- *content
---

Check the last open minute and the closing time, which counts as closed.

```csharp
// Program.cs
using System;
using Contoso.Schedule;

var shop = new OpeningHours(new TimeOnly(9, 0), new TimeOnly(17, 0));
Console.WriteLine(shop.IsOpen(new TimeOnly(16, 59)));
Console.WriteLine(shop.IsOpen(new TimeOnly(17, 0)));
// True
// False
```
