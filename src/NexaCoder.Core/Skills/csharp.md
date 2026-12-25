---
name: csharp
description: C# code: threads, async, culture, files, changes that can fail half-way, LINQ, interfaces, .NET Framework 4.x
needs: *.cs, *.csproj, *.sln, C#, .cs, .NET, 클래스, 메서드, class, method
---

## Threads (스레드, 쓰레드, 멀티스레드, 멀티쓰레드, 동시에, 한꺼번에, 경쟁 상태, 교착, lock, thread, threads, thread-safe, concurrent, race, deadlock)
- One private readonly object guards the fields that belong together. Every read and write of them is inside lock, also Count, lookups and enumeration.
- Check and change in the same lock: two locked calls in a row are not safe together.
- Return a copy (ToList()) of a collection, never the collection or a lazy query over it.
- Raise events and call callbacks after the lock is released. Do not lock on this, a type or a string.
- await is not allowed inside lock: use SemaphoreSlim(1, 1), WaitAsync, and Release in finally.

## Async (비동기, 멈춥, 멈추, 멈춰, 기다리는 동안, 취소 토큰, 재시도, 다시 시도, 시간 초과, async, await, Task, CancellationToken, retry, timeout, cancellation)
- async all the way up: no .Result, .Wait() or GetAwaiter().GetResult(). async void only for event handlers.
- Pass the CancellationToken to every call that takes one, Task.Delay too. A catch that retries or logs must let a cancellation through: catch (Exception ex) when (ex is not OperationCanceledException).
- The last failure reaches the caller as it is: throw; and not throw ex;. No delay after the last attempt.
- In library code await with ConfigureAwait(false); not where controls are used afterwards.

## Files and CSV (파일을 읽, 파일에서 읽, 파일로 저장, 파일에 저장, 파일로 내보내, 내보내, 내보내기, 가져오기, 불러오, 인코딩, CSV, import, export, encoding, StreamReader, StreamWriter, TextReader)
- Open readers and writers with using, and name the encoding.
- CSV: a value with the separator, a quote or a line break goes in quotes, and a quote inside is doubled. Split(',') cannot read that back.
- Reading lines: trim the line before you look at its first character, and trim each part. RemoveEmptyEntries hides an empty column, so a check of parts.Length does not see it.
- Check a line completely before it changes anything. Say which line is wrong, by its number in the file.
- Use the line end the request names; WriteLine writes that of the PC.

## Numbers, dates and culture (소수점, 나라마다, 독일, 프랑스, 다른 언어, 언어 설정, 지역 설정, 문화권, 날짜 형식, 숫자 형식, 통화, 반올림, 환율, CSV, culture, locale, parse, format, rounding, invariant)
- Text for files and other programs: format and parse with CultureInfo.InvariantCulture, on both sides. $"{x}" and x.ToString() use the PC's culture: write FormattableString.Invariant($"...") or x.ToString(format, CultureInfo.InvariantCulture). Text for people keeps the current culture.
- Write a number for another program as it is. A format such as F2 rounds it: only when the number of decimals is given.
- decimal for money, never double. Math.Round rounds halves to the even digit: pass MidpointRounding.AwayFromZero for the usual rounding.
- Compare names and keys with StringComparison.OrdinalIgnoreCase, not with ToLower().

## Interfaces and moved members (인터페이스, 추출, 분리, 옮겨, 옮기, interface, extract, move, moved, signature)
- Call find_references first and change every place it lists, tests included.
- The interface has the members that callers use, with the same names and types. Fields, parameters and constructors take the interface; only the place that creates the object names the class.
- A public member cannot show an internal type: give both the same accessibility.
- Do not leave the old member behind as a forwarder unless the request asks for it.

## Changes that can fail half-way (실패하면, 실패한, 실패해도, 롤백, 던지, 던집, 던져, rollback, atomic, all or nothing, throw, throws)
- First check everything, then change: throw before the first field, item or file changes.
- Add up what belongs together before checking: the same item can be in several lines, and each of them alone would pass.
- ArgumentException and its kinds for a wrong argument, InvalidOperationException for a call at the wrong time. Say the value in the message.

## Collections and LINQ (집계, 묶어, 고객별, 상품별, 날짜별, 월별, 그룹, 이름순, 정렬, 순으로, 캐시, LINQ, GroupBy, OrderBy, Dictionary, sort, sorted, cache, distinct)
- A query runs again each time it is enumerated: ToList() before returning it or using it twice.
- Give equal items an order with ThenBy, and say how text is compared: OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).
- Max, Min, Average and First throw on an empty sequence.
- Do not change a collection inside foreach over it: RemoveAll, or go over ToList().
- Dictionary: TryGetValue instead of ContainsKey and the indexer; the comparer of the keys goes into the constructor.

## Events and disposal (이벤트, 구독, 메모리 누수, 리소스 해제, event, events, subscribe, leak, Dispose, IDisposable)
- Who subscribes to an object that lives longer has to unsubscribe: keep the handler in a method, not in a lambda.
- Raise with Changed?.Invoke(this, EventArgs.Empty), after the state is changed.
- A class with an IDisposable field that it created is IDisposable itself.

## Tests (테스트를 추가, 테스트도 추가, 테스트를 작성, 단위 테스트, 테스트 추가, unit test, unit tests, add a test, add tests, xUnit)
- One behaviour for each test. Take the expected value from the request, not from what the code gives.
- Choose input that needs no sum: one line with quantity 1 and the wanted total as its price.
- For a limit test three values: exactly the limit, just below, just above.
- After a refused call, assert also that nothing changed.

## New files in .NET Framework 4.x (새 파일, 새 클래스, 클래스를 추가, new file, new class)
- A classic project file (with TargetFrameworkVersion) lists its files: a new one needs <Compile Include="..." />.
- C# 9 at most there: no file-scoped namespace, global using, record struct, raw string, [1, 2] for a list, or primary constructor.
- Missing in 4.8: Contains(text, comparison), GetValueOrDefault, MaxBy, Chunk, File.ReadAllTextAsync, Random.Shared, ArgumentNullException.ThrowIfNull, Math.Clamp, ranges such as text[1..].
