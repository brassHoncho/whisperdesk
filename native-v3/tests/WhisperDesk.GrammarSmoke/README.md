# Real Harper grammar smoke

This console application exercises the production manifest, runtime owner and local polisher with fixed synthetic English text. It never opens a microphone, desktop target or clipboard. It accepts only the exact Harper executable pinned by Core.

Build the project, then invoke its DLL with the local .NET runtime:

```powershell
dotnet WhisperDesk.GrammarSmoke.dll --executable C:\absolute\harper-ls.exe --private-root C:\absolute\fresh-unique-directory
```

The private root must be absolute and must not already exist. Use a new directory for every run. Production ownership handles its epoch directories; the harness leaves the root in place for inspection and does not recursively remove files after failed cleanup. Use isolated process environment directories when checking whether the real runtime writes outside its configured private root.

Standard output is a JSON receipt with case identifiers, result enums, equality checks, timing and cleanup counts. It omits source/candidate text, supplied paths, exception messages and runtime diagnostics. Exit 0 means every fixed expectation passed and disposal reported Complete with zero retained epochs and no remaining epoch directories. Exit 1 means artifact/runtime/behavior/cleanup failure; exit 2 means invalid arguments. Cases not reached after runtime failure are absent and prevent success.

Startup has a separate 15-second cancellation limit. Each correction has the production 750 ms budget; the receipt distinguishes the result completion deadline from total wall time including failure cleanup. Expected corrections are explicit assertions, not claimed Harper compatibility: initial runs may expose real protocol or rule differences requiring investigation. This smoke does not establish destination insertion, microphone behavior, distribution rights, signing, network isolation or Store readiness.
