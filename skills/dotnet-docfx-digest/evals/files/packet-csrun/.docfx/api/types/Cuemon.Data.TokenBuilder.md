---
uid: Cuemon.Data.TokenBuilder
example:
- *content
---

Read a person record with four fields that arrives in two parts, and print the complete record.

```csharp
// Program.cs
using System;
using Cuemon.Data;

var person = new TokenBuilder(',', '"', 4);
person.Append("Alice,30,");
Console.WriteLine($"{person.IsValid}: {person}");
person.Append("New York,Engineer");
// True: Alice,30,New York,Engineer
```
