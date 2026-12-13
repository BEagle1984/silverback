# Throwaway prototypes

They answered [Prototype of the execution model and the buffered idle clock](https://github.com/BEagle1984/silverback-backlog/issues/350). None of this is production code. Both are based on `release/6.x` at `710410297`.

## ExecutionModel

A simulator of the new execution model with virtual time and a seeded scheduler.

```shell
dotnet run -c Release --project prototypes/ExecutionModel -- explore 50000
```

The other commands are `bugs <schedules>` (planted bugs), `clocks` (the clock rules compared) and `replay` (one seed).

## LegacyDrain

`legacy-drain.patch` wraps an incarnation around today's sequences, and adds the stress tests and the tests for nested sequences to the E2E project. Apply it on a scratch branch:

```shell
git apply --binary prototypes/LegacyDrain/legacy-drain.patch
```

| Environment variable | Effect |
| --- | --- |
| `SILVERBACK_DRAIN=off` | Only measures, without waiting for Dead |
| `SILVERBACK_DRAIN_SWEEP=1` | Enables the three rules for nested sequences |
| `SILVERBACK_DRAIN_CHAOS=<ms>` | Adds random delays to the tracked tasks |
| `SILVERBACK_DRAIN_LOG=<file>` | Logs `STUCK`, `LATE`, `OVERLAP`, `DEAD` and `REVOKE` lines |
| `SILVERBACK_DRAIN_BUG=<name>` | Leaves out one rule: `completing-only` (part of rule 1), `cause` (rule 2), `swallow` (rule 3), `cut-sweep-only` (part of rule 3), `partial-delay` (Retry delay). Other names plant a wait cycle |
| `STRESS_FIRST`, `STRESS_COUNT` | First seed and number of seeds of `DrainStressTests` |
