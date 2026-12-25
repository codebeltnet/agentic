# GitHub's generated notes

For a release between tags or an initial tagged release, GitHub's generated release notes can supply supporting evidence for first contributions. They are optional and not an exhaustive list of contributors, and they never replace the source inventory, the commit expansion or the inspection of the final diff.

## Request them

The [generate-notes endpoint](https://docs.github.com/en/rest/releases/releases#generate-release-notes-content-for-a-release) only generates text. It creates neither a release nor a tag, although it uses POST and can require the Contents write permission. Request exactly the repository and range of the release, and save the request inputs with the response beside the evidence:

```bash
gh api --method POST "repos/{owner}/{repo}/releases/generate-notes" -f "tag_name={currentRef}" -f "previous_tag_name={previousRef}" --jq '{request: {repository: "{owner}/{repo}", tag_name: "{currentRef}", previous_tag_name: "{previousRef}"}, response: .}' > <temporary-directory>/generated-notes.json
dnx Codebelt.Agentic.Cli --yes -- collect-release-evidence collect <owner/repo> <previous-ref> <current-ref> --generated-notes <temporary-directory>/generated-notes.json --output <temporary-directory>/release-evidence.json
```

- **Initial release:** omit `previous_tag_name` from the request and from the recorded `request` object, and collect with `--initial-release` and only the current ref.
- **Target tag does not exist yet:** pass the verified current SHA as `target_commitish`, record it in the `request` object, and collect with that SHA as the current ref.
- **Supplied offline response:** wrap it the same way, as `{"request": {...}, "response": {...}}`.

Check that the command succeeded before you use its output. An authentication failure, an unsupported range or a malformed response is not evidence of zero newcomers.

## Use them

The collector rejects a response unless its recorded repository, `previous_tag_name` and `tag_name` (or `target_commitish`) match the collected range, the response's own `**Full Changelog**` link describes that range, and its pull requests and authors match the evidence. A mismatch leaves the evidence incomplete, because a narrower range silently omits newcomers. If the generated claims conflict with the history, collect again without `--generated-notes`.

Without the collector, check each `## New Contributors` entry against the pull requests in the range and their verified authors and co-authors. Add newcomers that the generated section omits when the history establishes them; an absent section does not prove that there are none.
