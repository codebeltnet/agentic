# Contoso.Framing

## Test retrospective · the messages that arrived with holes in them

> **Example.** This report shows the format with a small, synthetic defect. Its repository and commits are fictional: the links lead nowhere, and the commands illustrate reproduction steps and cannot be run as written. The results were measured on a throwaway copy of the code shown.

`FrameReader` reads messages from a stream. It had tests, and they passed. Given a stream that delivers its bytes in small pieces, as a network connection may do, it returned messages in which the last characters were replaced by zeros, and after the first one it lost its place in the stream entirely.

The correction is one line. The interesting part is how convincing the code and its test looked before that, and that the two most obvious ways to improve the test would not have changed anything.

**In short**

- 🐛 `Read` asked the stream for five bytes and assumed that it got five. A stream may deliver fewer.
- 🔍 The test used a `MemoryStream`, which always delivers everything at once. It shared the assumption with the code.
- 💡 Neither a stronger assertion nor a slower stream reveals the defect alone. It takes **both together**.
- 🎓 The count that `Stream.Read` returns is an answer. Code that ignores it has not finished reading.

| Case | Original test | Regression on original | Regression on corrected | Conclusion |
| --- | --- | --- | --- | --- |
| [Messages with holes](#what-went-wrong) | PASSED | FAILED | PASSED | Confirmed |

The commit claims one correction, and there is one defect and one lesson, so this report has one case. A second effect of the change, on truncated streams, is a [change in behavior](#correction) and not counted as a defect.

---

<a id="what-went-wrong"></a>

## 🐛 What went wrong?

Two messages wait in a stream. Each starts with its length, followed by that many bytes:

```text
05 h e l l o   05 w o r l d
```

A caller expects `"hello"`, then `"world"`, then `null` because the stream has ended. When the stream hands out at most three bytes per call, as a socket may do, the original returned this instead:

| Call to `Read()` | Expected | Original |
| --- | --- | --- |
| 1st | `hello` | `hel` and 2 zero bytes |
| 2nd | `world` | 108 bytes: `o`, `05`, `w`, then 105 zeros |
| 3rd | `null` | 111 bytes: `rld`, then 108 zeros |
| 4th | `null` | `null` |

Two messages became three, none of them right, and no exception was thrown. To the caller this looks like corrupt data from the sender.

## 📜 What was promised?

The documentation of the class was clear: "Each message is one length byte, followed by that many bytes of payload", and `Read` returns "the payload of the message". A payload with invented zeros is not the payload, so the original broke its own documented contract.

The other contract matters just as much, because the code relied on it without saying so. This is what `Stream.Read(buffer, offset, count)` guarantees:

- It reads **at most** `count` bytes and returns how many it read.
- It may return fewer than requested although more will follow. A network stream returns what has arrived so far.
- Only the return value `0` means that the stream has ended, provided that at least one byte was requested.

The parameter type of `FrameReader` is `Stream`, so it accepts every stream that behaves like this.

## 🔬 How did the original work?

Verbatim from [`FrameReader.cs` at `8bba29c4`](https://git.example/contoso/framing/blob/8bba29c4c65e1818e24cee769e0670fd3aebe217/src/Contoso.Framing/FrameReader.cs#L8-L16):

```csharp
public byte[]? Read()
{
    var length = stream.ReadByte();
    if (length < 0) { return null; }

    var payload = new byte[length];
    stream.Read(payload, 0, length);
    return payload;
}
```

The method allocates the full array first and then asks the stream to fill it. The statement `stream.Read(payload, 0, length);` stands alone: nobody looks at the number that it returns. If only three bytes arrive, the other two elements keep their initial value of zero, and the array still has the right length.

The second half of the damage happens on the next call. The two missing bytes are still in the stream, and the next `ReadByte` takes the first of them for a length:

| Step | Bytes taken from the stream | Meaning in the original | Still in the stream |
| --- | --- | --- | --- |
| `ReadByte` | `05` | length 5 | `h e l l o 05 w o r l d` |
| `Read` | `h e l` | payload, 2 bytes missing | `l o 05 w o r l d` |
| `ReadByte` | `l` = 108 | **length 108** | `o 05 w o r l d` |
| `Read` | `o 05 w` | payload, 105 bytes missing | `o r l d` |
| `ReadByte` | `o` = 111 | **length 111** | `r l d` |
| `Read` | `r l d` | payload, 108 bytes missing | nothing |

Follow the last column: from the second row on, the reader and the stream disagree about where a message begins, and nothing brings them together again.

## ✅ What did the test get right?

Verbatim from [`FrameReaderTest.cs` at `8bba29c4`](https://git.example/contoso/framing/blob/8bba29c4c65e1818e24cee769e0670fd3aebe217/test/Contoso.Framing.Tests/FrameReaderTest.cs#L7-L16):

```csharp
[Fact]
public void Read_ReturnsMessage()
{
    var sut = new FrameReader(new MemoryStream([5, .. "hello"u8]));

    var message = sut.Read();

    Assert.NotNull(message);
    Assert.Equal(5, message.Length);
}
```

This test is worth keeping. For one input, whose first byte is 5, it establishes that `Read` returns a message and that the message has five bytes. A reader that returned nothing, or all six bytes of the input, would fail. It does not establish more than that: a reader that kept the length byte and dropped the last character, or that always returned five fixed bytes, would pass as well. A second test covers the end of the stream.

## 🔍 What did it not ask?

Two things, and they are not equally important.

**The assertion stops at the length.** `message.Length` is the size of an array that the method allocated *before* it read anything. It would be 5 even if `stream.Read` delivered nothing at all. The test checks the reader's intention, not its result.

**The stream is too polite.** A `MemoryStream` has all its bytes in memory and copies as many as requested. It is a perfectly valid stream that happens never to use the freedom that the contract gives it.

The implementation assumed that one call to `Read` fills the buffer. The test supplied a stream for which this is always true. Code and test agreed, and that agreement felt like proof.

## 🧪 Would this have caught it?

Imagine the review. Somebody says "assert the content", somebody else "use a bigger message", a third "try it with a slow stream". Each variation below changes the original test accordingly and was executed against the original code:

| Stream | Assertion | Result on original |
| --- | --- | --- |
| `MemoryStream` | Length *(the original test)* | PASSED |
| `MemoryStream` | Content | PASSED |
| `MemoryStream`, 255 bytes | Content | PASSED |
| At most 3 bytes per read | Length | PASSED |
| At most 3 bytes per read | Content | **FAILED**: `[104, 101, 108, 0, 0]` |

All five pass on the corrected code.

- **"Assert the content"** is good advice, and it changes nothing here: a `MemoryStream` really does deliver `hello`.
- **"Use a bigger message"** sounds like stress, but size is not what makes a stream deliver in pieces.
- **"Use a slow stream"** creates exactly the right situation, and then the length assertion looks away.

## 💡 What made the difference?

Only the combination turns red: a stream that delivers less than requested, **and** an assertion that looks at the bytes. The input makes the defect happen, the assertion makes it visible.

You do not need to know the defect to get there. Start with the signature: the constructor accepts any `Stream`. Then ask what the least cooperative object of that type may do while still keeping its contract. For `Stream` the documentation answers directly: return fewer bytes than requested. That is the stream to test with, whatever the code under test looks like.

There was also a witness that nobody heard. When the original is built, the compiler output contains `warning CA2022: Avoid inexact read with 'System.IO.Stream.Read(byte[], int, int)'` for exactly this line.

## 🧑‍💻 What does the better test look like?

The correction brought this test, verbatim from [`FrameReaderTest.cs` at `2d4829fa`](https://git.example/contoso/framing/blob/2d4829fa6b19dc1fc6be3e080f60b38e406688e6/test/Contoso.Framing.Tests/FrameReaderTest.cs#L26-L45):

```csharp
[Theory]
[InlineData(1)]
[InlineData(3)]
[InlineData(64)]
public void Read_ReturnsEveryMessage_WhenStreamDeliversSmallPieces(int bytesPerRead)
{
    var sut = new FrameReader(new PiecemealStream([5, .. "hello"u8, 5, .. "world"u8], bytesPerRead));

    Assert.Equal("hello"u8.ToArray(), sut.Read());
    Assert.Equal("world"u8.ToArray(), sut.Read());
    Assert.Null(sut.Read());
}

/// <summary>Returns at most a few bytes per read, as a network connection may do.</summary>
private sealed class PiecemealStream(byte[] content, int bytesPerRead) : MemoryStream(content)
{
    public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, bytesPerRead));

    public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, bytesPerRead)]);
}
```

- The first assertion finds the zeros. The second would find a reader that has lost its place, even if the first message happened to be complete. `Assert.Null` checks that the reader has arrived at the end of this input.
- `PiecemealStream` overrides both forms of `Read`. With only one of them, a later change of the implementation could bypass the double, and the test would silently become polite again.
- The case with 64 bytes per read also passes on the original. It does not detect the defect; it documents that complete reads keep working.

Keep the original test beside it. It is the shortest description of a single message. The smallest change that would have exposed the defect in it is two edits: wrap the stream, and compare with `"hello"u8.ToArray()`.

<a id="comparison"></a>

## 📊 What did the comparison show?

| Test | Original | Corrected |
| --- | --- | --- |
| Both original tests | 2 of 2 PASSED | 2 of 2 PASSED |
| Regression, 1 byte per read | FAILED | PASSED |
| Regression, 3 bytes per read | FAILED | PASSED |
| Regression, 64 bytes per read | PASSED | PASSED |

The failure with three bytes per read is the claimed defect, at the first assertion:

```text
Assert.Equal() Failure: Collections differ
                          ↓ (pos 3)
Expected: [104, 101, 108, 108, 111]
Actual:   [104, 101, 108, 0, 0]
```

<a id="correction"></a>

## 🔧 How was it corrected?

Verbatim from [`FrameReader.cs` at `2d4829fa`](https://git.example/contoso/framing/blob/2d4829fa6b19dc1fc6be3e080f60b38e406688e6/src/Contoso.Framing/FrameReader.cs#L13-L15):

```csharp
var payload = new byte[length];
stream.ReadExactly(payload);
return payload;
```

`ReadExactly` repeats the read until the buffer is full. It moves the loop, which is easy to forget, into the platform. Now the length of the array and the number of bytes read cannot disagree.

It also decides a question that the documentation had left open: what if the stream ends inside a message? For the bytes `05 h e l`, the original returned `hel` and two zeros. The corrected version throws an `EndOfStreamException`. Hardly anybody will miss the zeros, but a caller that treated them as a normal message now needs to handle an exception. No test covers this yet, and the documentation of `Read` does not mention it. Both would be worth adding.

## 🎓 What to do differently next time?

**When designing the code:** decide at every call to `Stream.Read` what happens if fewer bytes arrive. Either loop on the returned count or call a method that does, such as `ReadExactly` or `ReadAtLeast`. A statement that discards the count is a decision nobody made.

**When designing the test:** pick the double from the contract of the parameter, not from what is convenient to construct. `MemoryStream` is the easiest stream there is. If a test passes only because its input is easy, it documents the input.

> **The principle:** an abstraction is defined by what its least cooperative implementation may do. Write the code for that one, and test with it.

The same question helps with other types. What may a `TextReader` return from `Read`? How many bytes does one call to `Socket.Receive` deliver?

---

## 🔁 Appendix: reproduce the finding

*In this example the repository is fictional, so the steps illustrate the format.* You need Git, PowerShell 7 and the .NET SDK 10 or later. Set `$repository` to the address or the path of a clone. Everything else happens in a new temporary directory.

**1. Prepare both revisions.**

```powershell
$repository = 'https://git.example/contoso/framing.git'
$original = '8bba29c4c65e1818e24cee769e0670fd3aebe217'
$corrected = '2d4829fa6b19dc1fc6be3e080f60b38e406688e6'
$work = Join-Path ([IO.Path]::GetTempPath()) "framing-$(Get-Random)"

foreach ($side in @{ o = $original; c = $corrected }.GetEnumerator()) {
    git clone --quiet --no-checkout $repository "$work/$($side.Key)"
    git -C "$work/$($side.Key)" checkout --quiet --detach $side.Value
}
```

**2. Run the original tests on both.** Expected: 2 tests, none failed, on each side. The corrected revision only added to the test file, so the filter selects the two original tests there.

```powershell
foreach ($side in 'o', 'c') {
    dotnet run --project "$work/$side/test/Contoso.Framing.Tests" -c Release -- -method '*.Read_ReturnsMessage' -method '*.Read_ReturnsNull_WhenStreamHasEnded'
}
```

**3. Add the regression test to the original, then run it on both.** `Set-Content` gives the file a new timestamp, so the build picks it up.

```powershell
$test = 'test/Contoso.Framing.Tests/FrameReaderTest.cs'
git -C "$work/c" show "${corrected}:$test" | Set-Content "$work/o/$test"

foreach ($side in 'o', 'c') {
    dotnet run --project "$work/$side/test/Contoso.Framing.Tests" -c Release -- -method '*.Read_ReturnsEveryMessage_*'
}
```

Expected: 3 tests on each side. On the original, 2 fail with the message shown [above](#comparison). On the corrected revision none fail.

**4. Run the variations.** This class was written for this report and exists in neither revision.

```powershell
@'
using Xunit;

namespace Contoso.Framing;

public class FrameReaderVariationTest
{
    private static readonly byte[] Hello = [5, .. "hello"u8];

    private static readonly byte[] Large = [255, .. Enumerable.Range(1, 255).Select(i => (byte)i)];

    [Fact]
    public void WholeReads_Length() => Assert.Equal(5, new FrameReader(new MemoryStream(Hello)).Read()!.Length);

    [Fact]
    public void WholeReads_Content() => Assert.Equal("hello"u8.ToArray(), new FrameReader(new MemoryStream(Hello)).Read());

    [Fact]
    public void WholeReads_LargeContent() => Assert.Equal(Large[1..], new FrameReader(new MemoryStream(Large)).Read());

    [Fact]
    public void SmallReads_Length() => Assert.Equal(5, new FrameReader(new PiecemealStream(Hello, 3)).Read()!.Length);

    [Fact]
    public void SmallReads_Content() => Assert.Equal("hello"u8.ToArray(), new FrameReader(new PiecemealStream(Hello, 3)).Read());

    private sealed class PiecemealStream(byte[] content, int bytesPerRead) : MemoryStream(content)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, bytesPerRead));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, bytesPerRead)]);
    }
}
'@ | Set-Content "$work/variations.cs"

foreach ($side in 'o', 'c') {
    Copy-Item "$work/variations.cs" "$work/$side/test/Contoso.Framing.Tests/FrameReaderVariationTest.cs"
    dotnet run --project "$work/$side/test/Contoso.Framing.Tests" -c Release -- -class Contoso.Framing.FrameReaderVariationTest
}
```

Expected: 5 tests on each side. On the original only `SmallReads_Content` fails. On the corrected revision none fail.

**5. Clean up.**

```powershell
Remove-Item -Recurse -Force $work
```

## 📎 Appendix: provenance

| Role | Commit |
| --- | --- |
| Original, contains the defect | `8bba29c4c65e1818e24cee769e0670fd3aebe217` |
| Correction and regression test | `2d4829fa6b19dc1fc6be3e080f60b38e406688e6` |

- Executed with .NET SDK 11.0.101 and runtime 10.0.16 for `net10.0` on Windows, with xunit.v3 4.0.4.
- The historical test and the regression test ran unmodified. The five variations and the trace of the calls in [What went wrong?](#what-went-wrong) were written for this report.
- Not executed: other operating systems and a real network connection. The three bytes per read are a legal behavior of a stream, not a recording of one.
