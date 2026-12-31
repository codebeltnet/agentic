# Retries of the feed client (2.4.0)

- `FeedClient.GetAsync` asks the feed at most `FeedOptions.MaxAttempts` times, which is 5, and returns the last status.
- Only 429 and 5xx are temporary. Every other status is returned at once.
- The wait doubles from 2 seconds and never exceeds `Backoff.Maximum`, for any attempt.
- `FeedOptions.WorstCaseWait` is the exact sum of the waits of a call that never succeeds. The job scheduler uses it as its limit.
- Cancelling the call also ends a wait.
- `FeedClient` returns the status instead of throwing. Consumers of 2.x depend on that.
- `Retry-After` is not part of 2.4.0. It is planned for 2.5.0 together with the scheduler.
