# Cross-version checks

An update replaces tman while its runs go on, so an older and a newer tman share one store until the last old run has ended. These checks run
two real programs on one throwaway store. They are not part of `dotnet test`; CI runs them for each change against the two newest
published releases (`cross-version` in `.github/workflows/ci.yml`). The rule they hold a change to is in `docs/design/scheduling.md` §22.

```sh
dotnet publish tman.csproj -c Release -r linux-x64 --self-contained -p:Version=99.0.0-test -o .statewalk/xver/new
tests/CrossVersion/published.sh .statewalk/xver            # the two newest releases; prints their paths
tests/CrossVersion/swap.py --old .statewalk/xver/<version>/tman --new .statewalk/xver/new/tman
OLD=.statewalk/xver/<version>/tman NEW=.statewalk/xver/new/tman bash tests/CrossVersion/xver.sh
```

`swap.py` swaps the two at one path, back and forth, while small runs sleep, wait, are held and are reserved. It prints how many of each were
under way at the swaps, and checks that no run was ended or ran twice, no hold or booking was lost, no more was at work at once than the queue
has, and nobody lost a place in line. The verdict is taken from the times the jobs write themselves, not from what tman says. It then
puts something at tman's path that cannot pass, writes a config that neither can read, and raises a budget under a waiting run. (A config that only the newer one reads is a unit test, `QueueBudgetReloadTests`: no released setting is refused by 0.28 or 0.29.)

`xver.sh` checks what the older one does with a run that waits in several queues (`--also-queue`): it must neither admit it on its own queue
alone, nor oversubscribe beside it once it is admitted, nor drop the slot it holds elsewhere when it sweeps or kills.

`installer.sh` and `installer.ps1` run `install.sh` and `install.ps1` over an installed tman with a run under way, with nothing downloaded and in a
throwaway folder: the run goes on, and a release that does not work leaves the installed one as it was.

All read as `PASS`/`FAIL` lines. Exit 0: all passed; 1: one failed; 4: a precondition did not hold (`invalid: ...`), which is neither.
