////////////////////////////////////////////////////////////////////////////
//
// GitReader - Lightweight Git local repository traversal library.
// Copyright (c) Kouji Matsui (@kozy_kekyo, @kekyo@mi.kekyo.net)
//
// Licensed under Apache-v2: https://opensource.org/licenses/Apache-2.0
//
////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository.IO;

namespace GitOrbita.Repository.Internal;

#if !DEBUG
[DebuggerStepThrough]
#endif
internal static class Utilities
{
    public static readonly bool IsWindows =
        Environment.OSVersion.Platform.ToString().StartsWith("Win");

    public static readonly Encoding UTF8 = new UTF8Encoding(false, true);

    // Imported from corefx.
    private const long TicksPerMillisecond = 10000;
    private const long TicksPerSecond = TicksPerMillisecond * 1000;
    private const long TicksPerMinute = TicksPerSecond * 60;
    private const long TicksPerHour = TicksPerMinute * 60;
    private const long TicksPerDay = TicksPerHour * 24;
    private const int DaysPerYear = 365;
    private const int DaysPer4Years = DaysPerYear * 4 + 1;
    private const int DaysPer100Years = DaysPer4Years * 25 - 1;
    private const int DaysPer400Years = DaysPer100Years * 4 + 1;
    private const int DaysTo1970 = DaysPer400Years * 4 + DaysPer100Years * 3 + DaysPer4Years * 17 + DaysPerYear;
    private const long UnixEpochTicks = DaysTo1970 * TicksPerDay;
    private const long UnixEpochSeconds = UnixEpochTicks / TimeSpan.TicksPerSecond;

    public static DateTimeOffset FromUnixTimeSeconds(long seconds, TimeSpan offset)
    {
        var ticks = seconds * TimeSpan.TicksPerSecond + UnixEpochTicks;
        return new(new DateTime(ticks) + offset, offset);
    }


    public static DateTimeOffset TruncateMilliseconds(DateTimeOffset date) =>
        new(date.Year, date.Month, date.Day, date.Hour, date.Minute, date.Second, date.Offset);

    public static readonly TimeSpan Infinite =
        Timeout.InfiniteTimeSpan;

    public static bool TryParse<TEnum>(string str, bool ignoreCase, out TEnum value)
        where TEnum : struct, Enum =>
        Enum.TryParse(str, ignoreCase, out value);


    public static void MakeBigEndian(
        byte[] buffer, int index, int size)
    {
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(buffer, index, size);
        }
    }

    public static bool IsNullOrWhiteSpace(string? str) =>
        string.IsNullOrWhiteSpace(str);

    public static T[] Empty<T>() =>
        Array.Empty<T>();
    
    public static bool CollectionEqual<T>(this IEnumerable<T> a, IEnumerable<T> b) =>
        object.ReferenceEquals(a, b) ||
        a.SequenceEqual(b);

    [DebuggerStepThrough]
    public static IEnumerable<U> Collect<T, U>(
        this IEnumerable<T> enumerable,
        Func<T, U?> selector)
    {
        foreach (var item in enumerable)
        {
            if (selector(item) is U selected)
            {
                yield return selected;
            }
        }
    }

    [DebuggerStepThrough]
    public static IEnumerable<U> CollectValue<T, U>(
        this IEnumerable<T> enumerable,
        Func<T, U?> selector)
        where U : struct
    {
        foreach (var item in enumerable)
        {
            if (selector(item) is U selected)
            {
                yield return selected;
            }
        }
    }

    [DebuggerStepThrough]
    public static IEnumerable<T> Traverse<T>(
        this T value,
        Func<T, T?> selector)
        where T : class
    {
        while (true)
        {
            yield return value;
            if (selector(value) is not { } selected)
            {
                break;
            }
            value = selected;
        }
    }


    public static string? Tokenize(string str, char[] separators, ref int index)
    {
        var start = index;

        while (true)
        {
            if (index >= str.Length)
            {
                return null;
            }

            var ch = str[index];
            if (Array.IndexOf(separators, ch) == -1)
            {
                break;
            }

            index++;
        }

        do
        {
            var ch = str[index];
            if (Array.IndexOf(separators, ch) >= 0)
            {
                break;
            }

            index++;
        }
        while (index < str.Length);

        return str.Substring(start, index - start);
    }

#if DEBUG
    [DebuggerStepThrough]
    public static async Task<T[]> WhenAll<T>(IEnumerable<Task<T>> tasks)
    {
        // Sequential execution on `Debug` conditional.
        var results = new List<T>();
        foreach (var task in tasks)
        {
            results.Add(await task);
        }
        return results.ToArray();
    }

    [DebuggerStepThrough]
    public static async Task<T[]> WhenAll<T>(params Task<T>[] tasks)
    {
        var results = new T[tasks.Length];
        for (var index = 0; index < tasks.Length; index++)
        {
            results[index] = await tasks[index];
        }
        return results;
    }

    [DebuggerStepThrough]
    public static async Task WhenAll(IEnumerable<Task> tasks)
    {
        // Sequential execution on `Debug` conditional.
        foreach (var task in tasks)
        {
            await task;
        }
    }

    [DebuggerStepThrough]
    public static async Task WhenAll(params Task[] tasks)
    {
        // Sequential execution on `Debug` conditional.
        foreach (var task in tasks)
        {
            await task;
        }
    }

    [DebuggerStepThrough]
    public static async ValueTask<T[]> WhenAll<T>(IEnumerable<ValueTask<T>> tasks)
    {
        // Sequential execution on `Debug` conditional.
        var results = new List<T>();
        foreach (var task in tasks)
        {
            results.Add(await task);
        }
        return results.ToArray();
    }

    [DebuggerStepThrough]
    public static async ValueTask<T[]> WhenAll<T>(params ValueTask<T>[] tasks)
    {
        var results = new List<T>();
        foreach (var task in tasks)
        {
            results.Add(await task);
        }
        return results.ToArray();
    }

    [DebuggerStepThrough]
    public static async ValueTask WhenAll(IEnumerable<ValueTask> tasks)
    {
        // Sequential execution on `Debug` conditional.
        foreach (var task in tasks)
        {
            await task;
        }
    }

    [DebuggerStepThrough]
    public static async ValueTask WhenAll(params ValueTask[] tasks)
    {
        foreach (var task in tasks)
        {
            await task;
        }
    }
#else
    [DebuggerStepThrough]
    public static Task<T[]> WhenAll<T>(IEnumerable<Task<T>> tasks) =>
        Task.WhenAll(tasks);

    [DebuggerStepThrough]
    public static Task<T[]> WhenAll<T>(params Task<T>[] tasks) =>
        Task.WhenAll(tasks);

    [DebuggerStepThrough]
    public static Task WhenAll(IEnumerable<Task> tasks) =>
        Task.WhenAll(tasks);

    [DebuggerStepThrough]
    public static Task WhenAll(params Task[] tasks) =>
        Task.WhenAll(tasks);

    [DebuggerStepThrough]
    public static ValueTask<T[]> WhenAll<T>(IEnumerable<ValueTask<T>> tasks) =>
        WhenAll(
            // Implicit starting ValueTask'ed state machines just now.
            tasks.ToArray()
        );

    [DebuggerStepThrough]
    public static async ValueTask<T[]> WhenAll<T>(params ValueTask<T>[] tasks)
    {
        var results = new List<T>();
        foreach (var task in tasks)
        {
            results.Add(await task);
        }
        return results.ToArray();
    }

    [DebuggerStepThrough]
    public static ValueTask WhenAll(IEnumerable<ValueTask> tasks) =>
        WhenAll(
            // Implicit starting ValueTask'ed state machines just now.
            tasks.ToArray()
        );

    [DebuggerStepThrough]
    public static async ValueTask WhenAll(params ValueTask[] tasks)
    {
        foreach (var task in tasks)
        {
            await task;
        }
    }
#endif
    
    private static async Task<object?> RunInJoin<T>(Task<T> task) =>
        await task;

    [DebuggerStepThrough]
    public static async Task<PairResult<T0, T1>> Join<T0, T1>(
        Task<T0> task0, Task<T1> task1)
    {
        var results = await WhenAll(RunInJoin(task0), RunInJoin(task1));
        return new((T0)results[0]!, (T1)results[1]!);
    }

    [DebuggerStepThrough]
    public static async Task<PairResult<T0, T1, T2>> Join<T0, T1, T2>(
        Task<T0> task0, Task<T1> task1, Task<T2> task2)
    {
        var results = await WhenAll(RunInJoin(task0), RunInJoin(task1), RunInJoin(task2));
        return new((T0)results[0]!, (T1)results[1]!, (T2)results[2]!);
    }

    [DebuggerStepThrough]
    public static async Task<PairResult<T0, T1, T2, T3>> Join<T0, T1, T2, T3>(
        Task<T0> task0, Task<T1> task1, Task<T2> task2, Task<T3> task3)
    {
        var results = await WhenAll(RunInJoin(task0), RunInJoin(task1), RunInJoin(task2), RunInJoin(task3));
        return new((T0)results[0]!, (T1)results[1]!, (T2)results[2]!, (T3)results[3]!);
    }

    [DebuggerStepThrough]
    public static async Task<PairResult<T0, T1, T2, T3, T4>> Join<T0, T1, T2, T3, T4>(
        Task<T0> task0, Task<T1> task1, Task<T2> task2, Task<T3> task3, Task<T4> task4)
    {
        var results = await WhenAll(RunInJoin(task0), RunInJoin(task1), RunInJoin(task2), RunInJoin(task3), RunInJoin(task4));
        return new((T0)results[0]!, (T1)results[1]!, (T2)results[2]!, (T3)results[3]!, (T4)results[4]!);
    }

    private static async ValueTask<object?> RunInJoin<T>(ValueTask<T> task) =>
        await task;

    [DebuggerStepThrough]
    public static async ValueTask<PairResult<T0, T1>> Join<T0, T1>(
        ValueTask<T0> task0, ValueTask<T1> task1)
    {
        var results = await WhenAll(RunInJoin(task0), RunInJoin(task1));
        return new((T0)results[0]!, (T1)results[1]!);
    }

    [DebuggerStepThrough]
    public static async ValueTask<PairResult<T0, T1, T2>> Join<T0, T1, T2>(
        ValueTask<T0> task0, ValueTask<T1> task1, ValueTask<T2> task2)
    {
        var results = await WhenAll(RunInJoin(task0), RunInJoin(task1), RunInJoin(task2));
        return new((T0)results[0]!, (T1)results[1]!, (T2)results[2]!);
    }

    [DebuggerStepThrough]
    public static async ValueTask<PairResult<T0, T1, T2, T3>> Join<T0, T1, T2, T3>(
        ValueTask<T0> task0, ValueTask<T1> task1, ValueTask<T2> task2, ValueTask<T3> task3)
    {
        var results = await WhenAll(RunInJoin(task0), RunInJoin(task1), RunInJoin(task2), RunInJoin(task3));
        return new((T0)results[0]!, (T1)results[1]!, (T2)results[2]!, (T3)results[3]!);
    }

    [DebuggerStepThrough]
    public static async ValueTask<PairResult<T0, T1, T2, T3, T4>> Join<T0, T1, T2, T3, T4>(
        ValueTask<T0> task0, ValueTask<T1> task1, ValueTask<T2> task2, ValueTask<T3> task3, ValueTask<T4> task4)
    {
        var results = await WhenAll(RunInJoin(task0), RunInJoin(task1), RunInJoin(task2), RunInJoin(task3), RunInJoin(task4));
        return new((T0)results[0]!, (T1)results[1]!, (T2)results[2]!, (T3)results[3]!, (T4)results[4]!);
    }

    public static Task<T> FromResult<T>(T result) =>
        Task.FromResult(result);
    
    public static Task CompletedTask =>
        Task.CompletedTask;

    public static Task Delay(TimeSpan delay, CancellationToken ct) =>
        Task.Delay(delay, ct);









    public static Task CopyToAsync(
        this Stream from, Stream to, int bufferSize, BufferPool pool, CancellationToken ct) =>
        from.CopyToAsync(to, bufferSize, ct);

    public static int GetProcessId() =>
        Environment.ProcessId;

    public static string ToGitDateString(
        DateTimeOffset date)
    {
        var zone = date.Offset.TotalSeconds >= 0 ?
                string.Format(CultureInfo.InvariantCulture, "+{0:hhmm}", date.Offset) :
                string.Format(CultureInfo.InvariantCulture, "-{0:hhmm}", date.Offset);
        return string.Format(CultureInfo.InvariantCulture, "{0:ddd MMM d HH:mm:ss yyyy} {1}", date, zone);
    }

    public static string ToGitIsoDateString(
        DateTimeOffset date)
    {
        var zone = date.Offset.TotalSeconds >= 0 ?
                string.Format(CultureInfo.InvariantCulture, "+{0:hhmm}", date.Offset) :
                string.Format(CultureInfo.InvariantCulture, "-{0:hhmm}", date.Offset);
        return string.Format(CultureInfo.InvariantCulture, "{0:yyyy-MM-dd HH:mm:ss} {1}", date, zone);
    }

    public static string ToGitRawDateString(
        DateTimeOffset date)
    {
        var zone = date.Offset.TotalSeconds >= 0 ?
                string.Format(CultureInfo.InvariantCulture, "+{0:hhmm}", date.Offset) :
                string.Format(CultureInfo.InvariantCulture, "-{0:hhmm}", date.Offset);
        return $"{date.ToUnixTimeSeconds()} {zone}";
    }

    public static string ToGitAuthorString(
        Signature signature) =>
        signature.MailAddress is { } mailAddress ?
            $"{signature.Name} <{mailAddress}>" : signature.Name;

    public static void CrackGitMessage(string message, out string subject, out string body)
    {
        var index = message.IndexOf("\n\n", StringComparison.Ordinal);
        subject = ((index >= 0) ? message.Substring(0, index) : message).Trim('\n').Replace('\n', ' ');
        body = (index >= 0) ? message.Substring(index + 2) : string.Empty;
    }

    public static async ValueTask<ContentAddress> CalculateGitBlobHashAsync(
        Stream stream, long size, BufferPool bufferPool, CancellationToken ct)
    {
        // Git calculates ContentAddress as: "blob <size>\0<content>"
        var header = UTF8.GetBytes($"blob {size}\0");

        using var sha1 = System.Security.Cryptography.SHA1.Create();

        // Initialize SHA1 with header
        sha1.TransformBlock(header, 0, header.Length, null, 0);

        // Process stream content in chunks
        using var buffer = bufferPool.Take(65536);
        var totalRead = 0L;
        var finalBlockProcessed = false;
        int read;

        while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
        {
            totalRead += read;
            
            if (totalRead >= size)
            {
                // This is the final block (or we've read all expected data)
                var finalSize = read - (int)(totalRead - size);
                sha1.TransformFinalBlock(buffer, 0, finalSize);
                finalBlockProcessed = true;
                break;
            }
            else
            {
                // Intermediate block
                sha1.TransformBlock(buffer, 0, read, null, 0);
            }
        }
        
        // If no final block was processed, finalize with empty block
        if (!finalBlockProcessed)
        {
            sha1.TransformFinalBlock(Empty<byte>(), 0, 0);
        }
        
        return new ContentAddress(sha1.Hash!);
    }
}
