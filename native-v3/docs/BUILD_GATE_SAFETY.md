# Build-gate process safety

The September 20, 2026 memory incident came from two abandoned PowerShell workers
enumerating a 58,918,400-byte Harper executable through `Get-Content -AsByteStream`.
They accumulated approximately 54 GiB each. A tool returning partial output was
mistaken for process completion, and a second command was started while the first
was still running.

## Canonical commands

Run in PowerShell 7 from the repository root:

```powershell
# Uses the existing small .tools/latest-grammar-stage.txt pointer by default.
& ./native-v3/scripts/test-build-gates.ps1 -Suite Grammar

# Supply the prepared descriptor's independently recorded hash, not a new hash
# calculated from potentially changed contents.
& ./native-v3/scripts/test-build-gates.ps1 -Suite All `
    -GrammarStage 'C:\absolute\verified-grammar-stage' `
    -Descriptor 'C:\absolute\LocalEditPreviewBuild.g.cs' `
    -DescriptorSha256 '<recorded 64-character SHA-256>'

# Small synthetic regression suite; no app, model, or full build is launched.
& ./native-v3/scripts/test-bounded-gate-process.ps1
```

The existing local, Git-ignored `.tools/Test-VoiceEditBuildGates.ps1` now forwards
to the tracked canonical runner with `-Suite All`, including the Harper regression.
Its existing machine-specific descriptor and independently recorded hash remain
local; fresh checkouts use the canonical command with explicit inputs.

## Enforced limits

- Each worker gets **60 seconds**, including fixture copying, hashing, mutation,
  PowerShell startup, and validation-only MSBuild. The parameter can lower this
  deadline but cannot raise it beyond 60 seconds.
- The worker and its descendants share a **2 GiB committed-memory limit**.
  Windows job limits are configured and read back before the suspended worker is
  assigned and resumed. Limits can be lowered to 128 MiB. No breakaway is enabled.
- Closing the noninherited job handle kills its processes, including when the
  runner itself is terminated. Normal exit also checks for remaining descendants.
- Cleanup allows five seconds to confirm both the direct process exit and zero
  active job processes; output settlement allows at most three additional seconds.
- stdout and stderr share a **64 KiB retained-output budget**. Both pipes continue
  draining after that limit. Truncation fails a gate instead of hiding evidence.
- An exclusive workspace lock serializes both gate runs and runner self-tests.
  MSBuild uses one node, disables node reuse and shared compilation, and does not
  connect to a reusable MSBuild server.
- Timeout, unexpected exit, unexpected MSBuild error, truncation, leftover children,
  or uncertain cleanup stops the suite. There are no automatic retries. Unconfirmed
  cleanup writes `native-v3/artifacts/build-gates/cleanup-unconfirmed.json` before
  other receipts; both entry points refuse another run while that file exists.
  Investigate and confirm termination before manually clearing that blocker.

These limits protect processes launched through this runner. They do not place a
global ceiling on Codex, existing application processes, or unrelated older build
scripts. New build/test launchers must follow the repository's ownership, timeout,
and bounded-output rules; full compilation and inference need separately chosen
budgets.

The corruption case copies exactly three Harper runtime files to a new disposable
directory, checks the original pinned hash before and after, and changes one byte
using `FileStream.ReadByte/WriteByte`. The original executable is never opened for
writing or loaded as a byte-object pipeline. Expected failures require MSBuild
exit code 1 and the intended error from the expected project/targets file;
unrelated error diagnostics cannot turn a broken test into a pass.

Each case saves its configuration, capped logs, process ID, start time, exit status,
duration, applied memory limit, reported job peak, and cleanup result under a unique
`native-v3/artifacts/build-gates` directory. Preserve returned execution-session IDs
until the command reaches a terminal result: a tool yield is not process exit.

## Verification on September 20, 2026

- **17/17 real gate cases passed:** nine Grammar and eight Voice Edit cases. This
  invokes only validation targets; no app build or inference occurs.
- The real Harper corruption case reported roughly **71 MiB** peak job memory,
  with the expected pinned-artifact rejection and confirmed process-tree cleanup.
- **11 runner checks passed**, including timeout with descendants, early parent
  exit, abrupt runner termination, bounded output flooding, duplicate-run refusal,
  argument quoting, exit status, missing executable, and memory-limit denial.
- The included tiny binary-fixture suite passed **9/9 checks**, proving source
  preservation, exact single-byte mutation, unchanged length and sidecars, and
  rejection of reused destinations and empty executables.

Local evidence:

- `native-v3/artifacts/build-gates/ad953da6fd274d23b6a81963953bc373/results.json`
- `native-v3/artifacts/gate-runner-tests/857bed21ba5b4179a43ac59b6103f510/results.json`

The memory test proves a small control allocation succeeds and an allocation
larger than the verified 512 MiB test job limit is denied. It does not attempt to
exhaust system memory. Windows reported a peak above the limit during that denied
allocation, so the peak field is retained as diagnostic evidence rather than used
to infer a successful allocation or assert current memory consumption.

Windows limit semantics: [JOBOBJECT_EXTENDED_LIMIT_INFORMATION](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-jobobject_extended_limit_information).

## Elapsed deadline correction (September 20)

A later appearance build exposed a timeout classification defect. Its receipt at
`artifacts/resident-session/build-5792a81505824be49e375605a55968d0/process.json`
reported 1,576,853 milliseconds, exit 0 and TimedOut=false despite a 180-second
execution budget. Peak memory was 361 MiB and process cleanup was confirmed. This
receipt proves compilation, but is not accepted as a bounded verification pass.
The reason the machine/process spent that long is not established.

The helper previously made one WaitForSingleObject call using the remaining budget
and accepted a signaled process without checking elapsed time again. Windows 8+
excludes low-power time from that wait's timeout, which is one documented way its
result can diverge from an elapsed deadline:
https://learn.microsoft.com/en-us/windows/win32/api/synchapi/nf-synchapi-waitforsingleobject

The helper now waits in slices no longer than 250 ms and checks the same Stopwatch
deadline before and after every wait, including successful process exit. It also
checks the setup budget before resuming the suspended worker. Expiration follows
the existing owned-job termination and confirmed-cleanup path. A suspended or
unscheduled supervisor cannot execute enforcement while stopped; it rejects late
success and performs cleanup at its first resumed observation. Cleanup/output grace
remains separate from the execution budget.

All 12 runner checks passed with the correction, including four injected-clock
scenarios (late signal, late timeout, timely exit after an intermediate wait, and
an already expired deadline), plus real timeout/descendant, memory, output and
owner-exit checks. Evidence:
`artifacts/gate-runner-tests/63223abd12264fd081926463e81be82a/results.json`.
The appearance build was rerun with the corrected helper and passed in about
17 seconds at `artifacts/resident-session/build-75232985d65642188e1abc2081759ec9/app`.
