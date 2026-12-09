---
uid: Contoso.Text.Initials
example:
- *content
---

Shorten a full name to its upper-case initials, for example to label an avatar.

```csharp
// Program.cs
using System;
using Contoso.Text;

var author = "ada king lovelace";
var initials = Initials.Of(author);
Console.WriteLine($"{author}: {initials}");
// ada king lovelace: AKL
```
