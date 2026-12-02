---
uid: Cuemon.Alphanumeric
example:
- *content
---

Keep only the digits of a phone number.

```csharp
// Program.cs
using System;
using System.Linq;
using Cuemon;

var phone = "+45 12-34 56";
Console.WriteLine(string.Concat(phone.Where(c => Alphanumeric.Numbers.Contains(c))));
// 45123456
```
