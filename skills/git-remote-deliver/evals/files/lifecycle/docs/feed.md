# Feed client

`FeedClient` asks a feed that is temporarily unavailable again, up to three attempts in total, with a growing wait between them.

A call to a feed that never recovers waits 62 seconds in total. Plan the timeout of a job accordingly.
