# Overview page

`result/Index.md` helps readers understand the repository's concepts before they open a package page. It is not a package inventory, it does not repeat page summaries, and it does not amplify claims beyond them.

Use the exact headings of the generated overview prompt, currently `## Overview`, `## Concepts` and `## Usage guidance`.

## Concepts

1. Collect candidates from the `## Overview`, `## Key APIs`, `## Basic usage` and `## Usage guidance` sections of every completed package page.
2. Build from coverage first, then merge only true duplicates. A concept stays when dropping it would hide a substantial capability, extension model, boundary or trade-off of a package. Keep distinct capability domains apart even when they share a lower-level pattern, dependency or factory model, instead of folding them into one generic umbrella concept.
3. Check coverage against all package names and Key APIs before you write. A domain that disappeared needs its own concept or an explicit merge into a named related one, so that every package page contributes to at least one concept.
4. Write as many concepts as the pages support; there is no fixed number.

- Open `## Concepts` with a short paragraph before the first concept heading.
- Name concepts after ideas, patterns, boundaries, responsibilities or trade-offs, never after packages, and do not write one subsection per package.
- Connect packages in the prose where their responsibilities, dependencies or APIs relate. Link package pages only inline and relative, in the form shown below.
- With several packages, explain their coverage inside the concepts, without a package table unless the generated prompt asks for one. With a single package, skip package selection entirely and still explain the concepts that it introduces.
- Do not repeat API lists, Basic usage examples, installation commands or overview paragraphs from package pages.

```markdown
[Package.Name](Package.Name.md)
```

## Usage guidance

Separate evidence from inference:

- Project files can prove that a meta-package brings in other packages or framework references.
- Recommending the smaller package first is grounded when the generated instructions ask for "use less" guidance and the package boundaries support it.
- How developers actually behave is not proven by structure. Write "Avoid installing the aggregate package when..." or "Choose the aggregate package only when...".
