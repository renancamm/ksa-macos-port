# The benchmark's program

`KsaMetal.Benchmark.Cli.dll` is the program behind `./benchmark.sh`, which starts it on the port folder's .NET runtime.
It starts the game for a run, watches it, and writes the report, its page and the zip; it also compares runs. It is
compiled against nothing of the game. [The benchmark's README](../../game/benchmark/README.md) describes the benchmark,
its commands and options, and how a run works. What the program shares with the director in the game (the lineup, a
run's plan, store and record, the comparison) is in [`../../shared/benchmark/`](../../shared/benchmark/).

| File | What it holds |
|---|---|
| [`Command.cs`](Command.cs) | the command line: its usage, and the commands that play nothing |
| [`Run.cs`](Run.cs), [`RunGame.cs`](RunGame.cs), [`RunSettings.cs`](RunSettings.cs) | a run: its options and checks; its game sessions, started and watched; its documents folder and settings |
| [`Report.cs`](Report.cs), [`Terminal.cs`](Terminal.cs) | the program's entry and what it shows of runs; its Markdown laid out for a terminal |
| [`Compare.cs`](Compare.cs), [`Baselines.cs`](Baselines.cs) | two runs compared; the named runs to compare with |
| [`Study.cs`](Study.cs), [`Calibrate.cs`](Calibrate.cs) | `study`; `calibrate`, a test's noise profile |
| [`Query.cs`](Query.cs), [`Tools.cs`](Tools.cs) | `query` and `timeline`; the summaries of `profile` and `trace` |
| [`Power.cs`](Power.cs) | the GPU's power and clock while a game session plays |
| [`tests/`](tests/) | the tests, which need no game |
