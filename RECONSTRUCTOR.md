**English** | *(Ниже на русском)*

# IL2CPP Reconstructor Fork Extensions

This fork (`Raqsgg/BetterCpp2IL`, branch `il2cpp-reconstructor`) builds on [smartfish67png/BetterCpp2IL](https://github.com/smartfish67png/BetterCpp2IL) (`MIT License`, Copyright (c) 2020 Sam Byass) with custom IL2CPP analysis and C# reconstruction stages authored by **Raqsgg** (`Copyright (c) 2026 Raqsgg`).

Pairs with [WorkTwo-Tools](https://github.com/Raqsgg/WorkTwo-Tools) (Roslyn + AsmResolver sanitizer & verification CLI).

## What was added above upstream (`43850f6..HEAD`)

1. **x86 Switch Jump-Table Recovery (`X86JumpTableResolver`, `SwitchJumpTable`):**
   Recovers x86 switch jump tables directly into the control-flow graph (CFG), IL switch nodes, and C# `switch` statements.
2. **Condition & Operand Recovery:**
   Fixes `sub` / `dec` processor flag handling, call operand slots, `throw` phi-node typing, and guard trampolines.
3. **Scale & Diagnostic IR (`annotated_ir`, `AnnotatedIrOutputFormat`):**
   Scales CFG, stack, and local analysis passes, forwards `Newobj` constructor arguments, and adds an `annotated_ir` output format for inspecting IR/register state.
4. **Type & Syntax Reconstruction (Stage 5):**
   Recovers generic arguments, explicit interface implementations, buffered `using` directives, typed locals, and `runtime_class_init` guards.
5. **C# Output Polish (`CSharpSourceOutputFormat`):**
   Fixes coroutine `this` handling, generic methods/fields, static fields, `UIElements` aliasing, and local function visibility.

Verified on `Cpp2IL.Core.Tests`: **80/80** unit tests passing. On reference Unity IL2CPP classes, downstream C# compilation errors dropped ~13.2x (`14,431 -> 1,092`).

Run tests:
```powershell
dotnet test tests/Cpp2IL.Core.Tests/Cpp2IL.Core.Tests.csproj
```

---

## О доработках форка (на русском)

Этот форк ([Raqsgg/BetterCpp2IL](https://github.com/Raqsgg/BetterCpp2IL), ветка `il2cpp-reconstructor`) основан на открытом апстриме `smartfish67png/BetterCpp2IL` (лицензия MIT) и включает доработки пайплайна реконструкции IL2CPP -> C# от **Raqsgg** (`Copyright (c) 2026 Raqsgg`).

Работает в паре с набором [WorkTwo-Tools](https://github.com/Raqsgg/WorkTwo-Tools) (Roslyn + AsmResolver санитайзер и верификатор).

Основные изменения поверх апстрима (`43850f6..HEAD`):
- Восстановление `switch` из x86 jump-таблиц в CFG, IL и C# (`X86JumpTableResolver`, `SwitchJumpTable`).
- Фиксы флагов `sub/dec`, слотов аргументов вызовов, типизации `throw` phi-узлов и guard-трамплинов.
- Ускорение проходов CFG/стека/локалов, проброс аргументов конструктора `Newobj` и отладочный вывод `annotated_ir`.
- Восстановление generic-аргументов, явных реализаций интерфейсов, типизированных локалов и `runtime_class_init` guards.
- Доработка `CSharpSourceOutputFormat`: `this` в корутинах, дженерики, статические поля, `UIElements` алиасы и видимость локальных функций.

Тесты `tests/Cpp2IL.Core.Tests/Cpp2IL.Core.Tests.csproj`: **80/80** проходят; на эталонных классах Unity число ошибок компиляции снижено с `14 431` до `1 092` (~13.2x).
