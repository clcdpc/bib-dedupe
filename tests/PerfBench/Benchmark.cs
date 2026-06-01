using System;
using System.Collections.Generic;
using System.Linq;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;

[MemoryDiagnoser]
public class Benchmark
{
    private IEnumerable<int> _rows;

    [GlobalSetup]
    public void Setup()
    {
        _rows = Enumerable.Range(0, 1000).ToArray(); // Simulating result from QueryAsync which returns IEnumerable
    }

    [Benchmark(Baseline = true)]
    public void WithToList()
    {
        // Simulated issue: ToList() creates a List and iterates the enumerable,
        // then Count is used to size another List, and finally we iterate again.
        var rowsList = _rows.ToList();
        var decisions = new List<int>(rowsList.Count);
        foreach (var row in rowsList)
        {
            decisions.Add(row);
        }
    }

    [Benchmark]
    public void WithoutToList()
    {
        // Better way: Just iterate once
        // However, if we don't have .Count, the List will resize.
        // Let's use TryGetNonEnumeratedCount to size the list if possible (since Dapper QueryAsync returns an array-backed structure typically)
        int count = 0;
        if (_rows.TryGetNonEnumeratedCount(out int nonEnumeratedCount)) {
            count = nonEnumeratedCount;
        }

        var decisions = new List<int>(count);
        foreach (var row in _rows)
        {
            decisions.Add(row);
        }
    }
}

public class Program
{
    public static void Main(string[] args)
    {
        var summary = BenchmarkRunner.Run<Benchmark>();
    }
}
