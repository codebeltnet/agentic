---
uid: Contoso.Text.Slug
example:
- *content
---

Create an address segment from an article title.

```csharp
// Program.cs
using System;
using Contoso.Text;

Console.WriteLine(Slug.Create("Ten  Tips for Testing"));
// ten-tips-for-testing
```
