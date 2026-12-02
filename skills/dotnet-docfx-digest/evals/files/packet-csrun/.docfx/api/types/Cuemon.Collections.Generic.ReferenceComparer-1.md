---
uid: Cuemon.Collections.Generic.ReferenceComparer`1
example:
- *content
---

Order objects of related types so that the most derived type comes first. The example declares a small hierarchy in which `Puppy` inherits `Dog` and `Dog` inherits `Animal`, sorts one object of each type, and prints them in the resulting order.

```csharp
// Program.cs
using System;
using System.Linq;
using Cuemon.Collections.Generic;

Animal[] animals = [new Dog(), new Animal(), new Puppy()];
foreach (var animal in animals.OrderBy(a => a, ReferenceComparer<Animal>.Default))
{
    Console.WriteLine(animal.Describe());
}
// puppy
// dog
// animal

public class Animal
{
    public virtual string Describe() => "animal";
}

public class Dog : Animal
{
    public override string Describe() => "dog";
}

public class Puppy : Dog
{
    public override string Describe() => "puppy";
}
```
