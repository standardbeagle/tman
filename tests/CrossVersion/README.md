# Cross-version checks

`xver.sh` runs an older tman (the one on `PATH`) beside the build in this checkout on one store, and checks what the older one does with a
run that waits in several queues (`--also-queue`): it must neither admit it on its own queue alone, nor oversubscribe beside it once it is
admitted, nor drop the slot it holds elsewhere when it sweeps or kills. It is not part of `dotnet test` (it needs an older install); run it
before a release that changes what a record carries, and read its `PASS`/`FAIL` lines. Exit 0: all passed. Exit 4: a precondition did
not hold (`invalid: ...`), which is neither a pass nor a fail.

It found two faults the unit tests could not: a run's own copy of its record writing the waiting schema back at every heartbeat, and a
field an older tman drops when it rewrites a record.
