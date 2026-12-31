# Feed client

`FeedClient` asks a feed that is temporarily unavailable again, up to five attempts in total, with a growing wait between them.

A call to a feed that never recovers waits 30 seconds in total. Plan the timeout of a job accordingly.
