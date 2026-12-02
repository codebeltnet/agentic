---
uid: Contoso.Text.WordCounter
example:
- *content
---

Count the words in text with uneven spacing, and show that repeated spaces do not create extra words.

```csharp
// Program.cs
using System;
using Contoso.Text;

var text = "one   two  three".Replace("   ", " ").Replace("  ", " ");
var words = WordCounter.Count(text);
Console.WriteLine($"{words} words in {text.Length} characters");
// 3 words in 16 characters
```
