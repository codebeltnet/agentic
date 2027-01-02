# Parameter Form

Use this form for the Step 3 gate, when pending worktree changes exist and yolo/auto mode is not active. Present one field at a time with the host's native structured input controls. Without native controls, use the plain-text fallback. Both have the same meaning.

## Fields

### include_pending_changes
- **type:** single-choice
- **prompt:** "I found pending changes not yet committed for release `{release_label}`: `{staged_count}` staged, `{unstaged_count}` unstaged, `{untracked_count}` untracked. Include them in the changelog draft? Yes / No / Custom"
- **choices:**
  - Yes: include all pending staged, unstaged, and untracked changes in addition to the committed range
  - No: use committed history only
  - Custom: collect a narrower pending scope
- **default:** No
- **required:** true

### custom_pending_scope
- **type:** text
- **prompt:** "Which pending changes should I include?"
- **choices:** none
- **default:** none
- **placeholder:** "e.g. staged only, exclude untracked"
- **required:** true
- **condition:** ask only when `include_pending_changes` is `Custom`

## Presentation Rules

1. Take the values from the actual repository state before you show the form: `{release_label}` is the visible target, such as `1.2.3` or `Unreleased`, and the counts cover staged changes, unstaged changes to tracked files, and untracked files.
2. Wait for the answer to one field before you present the next.
3. Plain-text fallback for the first field:
   ```text
   Field: include_pending_changes
   I found pending changes not yet committed for release {release_label}: {staged_count} staged, {unstaged_count} unstaged, {untracked_count} untracked. Include them in the changelog draft? Yes / No / Custom
   1. Yes
   2. No
   3. Custom
   ```
   Accept the number or the option text, and restate the normalized value in one short line.
4. After all fields are collected, present this summary and ask for confirmation before you proceed:
   ```text
   Pending change handling:
     Release:   {release_label}
     Staged:    {staged_count}
     Unstaged:  {unstaged_count}
     Untracked: {untracked_count}
     Decision:  {resolved_scope}

   Proceed with this changelog scope?
   ```
