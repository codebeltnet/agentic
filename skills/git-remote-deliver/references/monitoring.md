# Monitor

Read this before you wait for checks or reviews.

## Start and verify

1. Take `repository`, `head_sha` and `watch_state` from the latest inspection. `watch_state` is null when its evidence was incomplete: inspect again first.
2. Choose how long one watch may take. `--timeout-seconds` is 540 by default, because many hosts stop a command after ten minutes. Stay below the limit of your host: raise the limit of the call, or lower this value. When your host runs commands in the background and wakes you when they end, use that with a longer time, such as 3600, and a `--progress-file` in a temporary directory.
3. Read stderr or the progress file until `observation 1 at ...` appears, normally within half a minute. Only then is the pull request being watched. In the foreground, the returned JSON shows the same in `observations`.
4. While it runs in the background, use the time for work that does not depend on the result.

The default interval of 60 seconds suits one pull request. Use `--interval-seconds 300` for several pull requests, or when only long jobs are left. Run one watch for each pull request.

## Outcomes

| `outcome` | Exit code | Next |
| --- | --- | --- |
| `check_failed` | 0 | [Failures](../SKILL.md#failures). Other jobs may still run. `reasons` names what is new. |
| `review_changed` | 0 | [Findings](../SKILL.md#findings). |
| `merge_conflict` | 0 | Workflows for the pull request do not start until the conflict is gone. Updating the branch is not part of the grant: report it, and ask. |
| `head_changed` | 0 | Somebody pushed. Inspect and reassess everything. |
| `closed` | 0 | The delivery ends. Report it. |
| `completed` | 0 | Every check ended and none failed. That says nothing about findings or readiness, and `reasons` says when the required checks could not be read: go to [Finish](../SKILL.md#finish). |
| `deadline_reached` | 2 | Nothing new so far; `pending` lists what is missing. Watch again with the returned `watch_state`. When the same item stays missing much longer than earlier commits needed, investigate it. |
| `observation_failed` | 1 | GitHub could not be read several times in a row, and `last_error` says why. [Recover](#recover). |
| `cancelled` | 1 | Somebody stopped it. If that was the person, leave it off and say so. Start it again only when it was neither the person nor you. |

Edited bot summaries do not end a watch while checks run. They are reported with `completed`. When the checks ended and a review of the current commit is still due, add `--await-review`, which waits for the next review or comment. A reviewer may never come back: after about 15 minutes report the last commit that it covered, as [automated-review.md](automated-review.md) says.

After your own push, reply or retry, inspect first and start from that `watch_state`.

## Recover

A watch that ended without JSON, or whose progress file is older than three intervals, is dead, whatever its exit code says. Unless the person stopped it, do this without asking:

1. `inspect --reviews`, and act on what was missed.
2. Find the cause in `last_error` or stderr. A rate limit passes at the time that GitHub names. An outage passes too: wait a few minutes. Missing authentication or access needs the person, with the exact message.
3. Start the watch again and verify its first observation.
4. Say in the next report since when nobody was watching.

When `watch` itself does not work, repeat `inspect` in the foreground every one to five minutes, and compare `head_sha`, `checks`, `workflow_runs` and `review_version` yourself. Do not put that into a background script: a script that cannot read the answer looks exactly like one that sees no change.

When the watch fails three times for the same reason and nothing you did changed that, stop, report the evidence and name what is needed.
