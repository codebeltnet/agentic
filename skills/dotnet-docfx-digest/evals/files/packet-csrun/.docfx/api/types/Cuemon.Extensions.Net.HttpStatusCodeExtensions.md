---
uid: Cuemon.Extensions.Net.HttpStatusCodeExtensions
example:
- *content
---

Decide what to do with each response. Follow redirections, retry only when the server failed, and stop when the request itself was wrong.

```csharp
// Program.cs
using System;
using System.Net;
using Cuemon.Extensions.Net;

HttpStatusCode[] responses = [HttpStatusCode.Continue, HttpStatusCode.OK, HttpStatusCode.Found, HttpStatusCode.NotFound, HttpStatusCode.BadGateway];
foreach (var response in responses)
{
    var action = response.IsInformationStatusCode() ? "wait"
        : response.IsSuccessStatusCode() ? "use"
        : response.IsRedirectionStatusCode() ? "follow"
        : response.IsClientErrorStatusCode() ? "retry"
        : response.IsServerErrorStatusCode() ? "stop"
        : "unknown";
    Console.WriteLine($"{(int)response}: {action}");
}
// 100: wait
// 200: use
// 302: follow
// 404: stop
// 502: retry
```
