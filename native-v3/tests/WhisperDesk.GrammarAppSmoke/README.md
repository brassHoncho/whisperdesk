# Actual App grammar factory smoke

The console links the real App flow and uses `CreateEngineeringPreview` with grammar enabled, an always-available target predicate, and a settings delegate that always returns null. No target or insertion helper can be launched. There is no UI, microphone, clipboard or transcript input.

Place the exact Core-pinned Harper executable at `Runtime/grammar/harper-ls.exe` under this console's output directory. Invoke:

```powershell
dotnet WhisperDesk.GrammarAppSmoke.dll --private-root C:\absolute\fresh-unique-root
```

The root must be absolute and nonexistent. The receipt verifies that fresh default On is not explicit permission and creates no epoch, saved Off works without an epoch, and explicitly saved On warms the real pinned app-relative runtime without an insertion adapter. Capture must still be refused. Settings persistence is an intentionally empty callback; this is factory/runtime integration evidence, not database persistence or delivery evidence.

For a missing or corrupt executable, append `--expect-unavailable`. This mode requires verification to fail, saved On to remain unavailable and no epoch to be created. It cannot turn an unexpected valid-artifact runtime failure into a passing negative result.

JSON stdout reports booleans, enum names, timings and epoch counts; it excludes paths, exception messages and text. Exit 0 requires every expectation plus complete runtime cleanup, zero retained epochs and no remaining epoch directories. Exit 1 reports failure and exit 2 invalid arguments. The harness does not remove the root or conceal incomplete cleanup. Each run requires a new root. No desktop acceptance, insertion, signing, rights or Store claims follow from success.
