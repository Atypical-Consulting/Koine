---
title: "Target feature matrix"
description: "Which Koine construct each code target (C#, TypeScript, Python, PHP, Rust, Java, Kotlin) emits today, with evidence, and the issues that close each gap."
---

Koine compiles one model to seven code targets, but they are not equally mature. C# is the reference: it emits every construct and every opt-in layer. This page maps each construct to its status in every code target, so you can pick a target with your eyes open and so the parity work has one checklist. Every cell was read off the emitter source and its tests, not off the docs; the [evidence](#evidence-by-row) section names the file, method or test behind each one.

The parity work is tracked by the epic [#2099](https://github.com/Atypical-Consulting/Koine/issues/2099). Each 🟡 or ❌ cell links to its own issue.

:::note[Scope]
Only the **code** targets are compared. The spec/doc emitters (`glossary`, `docs`, `asyncapi`, `openapi`) describe the model rather than implement it, so they have no column. A brand-new language can also arrive without C# code once template-pack emit targets land ([#1938](https://github.com/Atypical-Consulting/Koine/issues/1938)).
:::

## Legend

| Mark | Meaning |
|---|---|
| ✅ | Supported: emits idiomatic code that compiles, proven by a snapshot and (for most rows) a real-toolchain test. |
| 🟡 | Partial: emitted, but something the C# reference does is missing; the linked issue says what. Also used for work **in progress** in an open PR or follow-up issue. |
| ❌ | Not supported: the construct is left out of the output, and `koine build` reports a `KOI1701` warning for it (an error with `--strict-target`). |
| n/a | The concept does not apply to that language. |

:::caution[Unsupported constructs are reported, not emitted]
A construct whose cell is ❌ is left out of that target's output. Since [#2221](https://github.com/Atypical-Consulting/Koine/issues/2221) the compiler says so: every use of it (a `versioned` aggregate, a `spec`, a `states` block, a policy, a subscription, an ACL translator, …) gets a `KOI1701` warning at its source line, and so does every `--layers` value, `layerFirst` layout, `--reference-only` or `--source-maps` the target cannot honour. Pass `--strict-target` (or set `diagnostics.KOI1701` to `error` in `koine.config`) to make the build fail instead. Each emitter declares its ❌ cells next to its own code (ADR 0033), and a test keeps that declaration and this page in step, so a gap PR flips both together. 🟡 cells are not reported: the construct is emitted, minus what the linked issue describes. The expression translators' `/* unsupported call */ false` fallback is not covered yet.
:::

## Maturity at a glance

| Target | ✅ | 🟡 partial | 🟡 in progress | ❌ | n/a | ✅ share |
|---|---:|---:|---:|---:|---:|---:|
| **C#** | 43 | 0 | 2 | 0 | 0 | 96% |
| **TypeScript** | 45 | 0 | 0 | 0 | 0 | 100% |
| **Python** | 45 | 0 | 0 | 0 | 0 | 100% |
| **PHP** | 43 | 0 | 0 | 2 | 0 | 96% |
| **Rust** | 43 | 0 | 0 | 2 | 0 | 96% |
| **Java** | 45 | 0 | 0 | 0 | 0 | 100% |
| **Kotlin** | 43 | 0 | 0 | 2 | 0 | 96% |

Counts are over the 45 rows below. In short: **C#** is complete (two layers carry open follow-ups). **TypeScript** covers every row. **Python** is complete: batch 3 added the application, API and realtime layers. **Java** covers every row: batch 5 added the framework-free API and realtime layers. **PHP** covers the tactical core, CQRS, the application and infrastructure layers (repositories, unit of work, outbox, pipeline behaviors), the layer-first layout, reference-only emit and source maps, and misses the API and realtime layers. **Rust** covers the tactical core, including versioned aggregates, state-machine guards, specifications and domain services, plus the shared-kernel module, the layer-first layout, reference-only emit, the application layer and the in-memory infrastructure layer; it misses the API and realtime layers. **Kotlin** covers the tactical core and, since [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065), the strategic/CQRS layer, since [#2207](https://github.com/Atypical-Consulting/Koine/issues/2207) the application layer and, since [#2211](https://github.com/Atypical-Consulting/Koine/issues/2211)–[#2213](https://github.com/Atypical-Consulting/Koine/issues/2213), the dependency-free infrastructure layer; its remaining gaps are the API and realtime layers.

## Tactical

| ID | Feature | C# | TypeScript | Python | PHP | Rust | Java | Kotlin |
|---|---|:-:|:-:|:-:|:-:|:-:|:-:|:-:|
| [T01](#ev-t01) | Value objects | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T02](#ev-t02) | Field typing, defaults, optional `T?` | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T03](#ev-t03) | Collection fields (`List`/`Set`/`Map`) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T04](#ev-t04) | Invariants (range, `when`, `matches` + ReDoS bound) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T05](#ev-t05) | Derived members | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T06](#ev-t06) | Smart enums (+ associated data) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T07](#ev-t07) | Quantity & `Range<T>` | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T08](#ev-t08) | Demand-driven VO operators | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T09](#ev-t09) | Entities (identity equality) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T10](#ev-t10) | Identity strategies (Guid / natural / sequence / declared) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T11](#ev-t11) | Aggregates (root marker, nested types) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T12](#ev-t12) | Optimistic concurrency (`versioned`) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T13](#ev-t13) | Commands (`requires`, `->`, `result`) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T14](#ev-t14) | Domain events + `emit` | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T15](#ev-t15) | State machines (transition guards) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T16](#ev-t16) | Factories (factory-only construction) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T17](#ev-t17) | Specifications | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T18](#ev-t18) | Domain services (pure + seam) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T19](#ev-t19) | Expressions core (arithmetic, strings, `if`, `now`) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T20](#ev-t20) | Collection ops + lambdas | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T21](#ev-t21) | Optional narrowing (`??`, `isPresent`, guards) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T22](#ev-t22) | Doc comments & `@deprecated` | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |

## Application / CQRS

| ID | Feature | C# | TypeScript | Python | PHP | Rust | Java | Kotlin |
|---|---|:-:|:-:|:-:|:-:|:-:|:-:|:-:|
| [A01](#ev-a01) | Repository & Unit of Work contracts | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [A02](#ev-a02) | Application services / use cases | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [A03](#ev-a03) | Read models + projection | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [A04](#ev-a04) | Queries + handler seam | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [A05](#ev-a05) | Policies | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [A06](#ev-a06) | Integration events (+ marker) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [A07](#ev-a07) | Publish clause (`IntegrationEvents`) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [A08](#ev-a08) | Subscribers (`IHandle<Event>`) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [A09](#ev-a09) | Concrete application layer (`--layers application`) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |

## Strategic

| ID | Feature | C# | TypeScript | Python | PHP | Rust | Java | Kotlin |
|---|---|:-:|:-:|:-:|:-:|:-:|:-:|:-:|
| [S01](#ev-s01) | Multi-context, `module`s & cross-context refs | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [S02](#ev-s02) | Namespace / package remap | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [S03](#ev-s03) | Shared kernel (dedicated kernel namespace) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [S04](#ev-s04) | ACL translators | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |

## Outer layers

| ID | Feature | C# | TypeScript | Python | PHP | Rust | Java | Kotlin |
|---|---|:-:|:-:|:-:|:-:|:-:|:-:|:-:|
| [O01](#ev-o01) | Infrastructure: repositories + unit of work | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [O02](#ev-o02) | Infrastructure: transactional outbox | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [O03](#ev-o03) | Infrastructure: pipeline behaviors + composition root | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [O04](#ev-o04) | API layer (`--layers api`, `@route`/`@auth`) | ✅ | ✅ | ✅ | ❌ [#2142](https://github.com/Atypical-Consulting/Koine/issues/2142) | ❌ [#2172](https://github.com/Atypical-Consulting/Koine/issues/2172) | ✅ | ❌ [#2214](https://github.com/Atypical-Consulting/Koine/issues/2214) |
| [O05](#ev-o05) | Realtime layer (`--layers realtime`) | 🟡 [#2084](https://github.com/Atypical-Consulting/Koine/issues/2084) | ✅ | ✅ | ❌ [#2143](https://github.com/Atypical-Consulting/Koine/issues/2143) | ❌ [#2173](https://github.com/Atypical-Consulting/Koine/issues/2173) | ✅ | ❌ [#2215](https://github.com/Atypical-Consulting/Koine/issues/2215) |
| [O06](#ev-o06) | Layer-first layout + arch test | 🟡 [#2087](https://github.com/Atypical-Consulting/Koine/issues/2087) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [O07](#ev-o07) | Reference-only emit & source maps | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |

## Quality

| ID | Feature | C# | TypeScript | Python | PHP | Rust | Java | Kotlin |
|---|---|:-:|:-:|:-:|:-:|:-:|:-:|:-:|
| [Q01](#ev-q01) | Snapshot coverage | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [Q02](#ev-q02) | Real-toolchain conformance | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [Q03](#ev-q03) | Template coverage | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |

## Evidence by row

C# file names are relative to `src/Koine.Emit.CSharp/`; test names are relative to `tests/Koine.Compiler.Tests/`. For the other targets the note names the emitter partial (`src/Koine.Emit.<Target>/`) or the test that proves the cell, and for a gap, what is missing.

<a id="ev-t01"></a>

**T01 · Value objects**

- **C#**: `CSharpEmitter.ValueObjects.cs :: EmitValueObject, WriteEqualityComponents`; proven by `GeneratedCodeTests.Member_less_value_object_compiles`.
- **TypeScript** ✅: `Types.cs` EmitValueObject; TypeScriptSnapshotTests.
- **Python** ✅: frozen dataclass, `__post_init__`; PythonValueObjectHashTests.
- **PHP** ✅: PhpEmitter.ValueObjects.cs EmitValueObject; PhpValueObjectEqualsTests.
- **Rust** ✅: private fields + `new() -> Result<Self, DomainError>`; RustSnapshotTests.
- **Java** ✅: record + compact ctor; JavaSnapshotTests.
- **Kotlin** ✅: `data class` + `init` guards; KotlinSnapshotTests.

<a id="ev-t02"></a>

**T02 · Field typing, defaults, optional `T?`**

- **C#**: `CSharpTypeMapper.cs :: Map; CSharpEmitter.cs :: AppendParam, AppendNullable`; proven by `R2OptionalityTests.Fixture_is_valid_and_compiles`.
- **TypeScript** ✅: TypeScriptTypeMapper.Map.
- **Python** ✅: PythonTypeMapperTests.
- **PHP** ✅: PhpDefaultValueTests, PhpGuardedOptionalTests.
- **Rust** ✅: `Option<T>`, `unwrap_or_else` defaults.
- **Java** ✅: JavaTypeMapper (BigDecimal/Instant/UUID/Optional).
- **Kotlin** ✅: KotlinTypeMapper; `Member_default_initializer_*` conformance.

<a id="ev-t03"></a>

**T03 · Collection fields (`List`/`Set`/`Map`)**

- **C#**: `CSharpEmitter.cs :: AppendCopyExpression, AppendBackingFieldPopulation`; proven by `GeneratedCodeTests.Value_object_with_collections_compares_by_content`.
- **TypeScript** ✅: `Types.cs` WriteAssignment copies every `List`/`Set`/`Map` ctor argument (`[...xs]`, `new Set(xs)`, `new Map(m)`); `TypeScriptParityBatch1Tests.Mutating_the_callers_collection_does_not_change_the_instance`.
- **Python** ✅: immutable `tuple`/`frozenset`/`Mapping` by type.
- **PHP** ✅: a `Set` constructor argument is de-duplicated (`array_values(array_unique(…, SORT_REGULAR))`); PhpParityBatch1Tests.
- **Rust** ✅: `Vec`/`HashSet`/`HashMap`; ownership replaces the copy.
- **Java** ✅: `List/Set/Map.copyOf` (JavaEmitter.ValueObjects.cs).
- **Kotlin** ✅: DefensiveCopy; `Kotlin_collection_value_objects_defensively_copy` snapshot.

<a id="ev-t04"></a>

**T04 · Invariants (range, `when`, `matches` + ReDoS bound)**

- **C#**: `CSharpEmitter.cs :: WriteInvariantGuards, WriteGuard, WriteGeneratedRegexMethods`; proven by `GeneratedCodeTests.Matches_invariant_emits_a_timeout_bounded_regex` (real per-call regex timeout).
- **TypeScript** ✅: `regexMatch` seam; timeout **plumbed** (JS has no sync regex timeout, documented in the invariants page).
- **Python** ✅: `re.search`, or `regex.search(timeout=)` when the budget is set.
- **PHP** ✅: `preg_match`; budget **substituted** by PCRE limits (documented).
- **Rust** ✅: linear-time `regex` crate: no ReDoS by construction.
- **Java** ✅: `koine.runtime.KoineRegex.matches` (cached pattern, deadline-checking `CharSequence`, `regexMatchTimeoutMs` honoured); `JavaConformanceTests.Regex_match_is_timeout_bounded_at_runtime`.
- **Kotlin** ✅: `matches` guards call `koine.runtime.KoineRegex.matches` (KotlinRuntime.cs): patterns are cached and the match runs over a deadline-checking `CharSequence`, honouring `regexMatchTimeoutMs` (default 1000 ms) with a contained `RegexTimeoutException`; proven by `KotlinConformanceTests.Emitted_kotlin_regex_guard_times_out_a_catastrophic_pattern`; listed in the invariants page ReDoS table.

<a id="ev-t05"></a>

**T05 · Derived members**

- **C#**: `CSharpExpressionTranslator.cs :: TryWriteDerivedBody`; proven by `DerivedMemberInvariantTests`.
- **TypeScript** ✅: getters; TypeScriptDerivedMemberInvariantTests.
- **Python** ✅: `@property`.
- **PHP** ✅: PhpDerivedMemberTests.
- **Rust** ✅: RustDerivedMemberInvariantTests (cargo).
- **Java** ✅: JavaDerivedMemberInvariantTests (javac).
- **Kotlin** ✅: `val x get() =`.

<a id="ev-t06"></a>

**T06 · Smart enums (+ associated data)**

- **C#**: `CSharpEmitter.cs :: EmitEnum, BuildEnumMemberMap`; proven by `SmartEnumTests.Smart_enum_exposes_name_value_all_and_equality`.
- **TypeScript** ✅: union + const object, All/FromName/FromValue/Match.
- **Python** ✅: PythonEmitter.Enums.cs.
- **PHP** ✅: int-backed enum, fromName/fromValue, associated data.
- **Rust** ✅: RustEmitter.Enums.cs emits `ALL`, `name()`, `value()` next to `from_name`/`from_value`/`match_`; RustParityBatch1Tests.Enum_all_name_and_value_behave runs it under cargo.
- **Java** ✅: Java `enum` with associated data; JavaEnumTests.
- **Kotlin** ✅: `fromValue`/`tryFromValue` (declaration index) and `fromKey`/`tryFromKey` on the companion (KotlinEmitter.Enums.cs); KotlinParityBatch1Tests.

<a id="ev-t07"></a>

**T07 · Quantity & `Range<T>`**

- **C#**: `CSharpEmitter.ValueObjects.cs :: WriteQuantityOperators; CSharpEmitter.Runtime.cs :: EmitRange`; proven by `R9ValueObjectTests.Quantity_mixed_unit_addition_is_prevented`.
- **TypeScript** ✅: WriteQuantityOps; runtime `Range` checks start<=end.
- **Python** ✅: unit-checked dunders; PyRuntime `Range`.
- **PHP** ✅: WriteQuantityOps; PhpRuntime `Range`.
- **Rust** 🟡 [#2149](https://github.com/Atypical-Consulting/Koine/issues/2149): unit-checked quantity ops OK, but `koine_runtime::Range::new` does not check `start <= end`.
- **Java** ✅: quantity `plus`/`minus` check the unit (JavaEmitter.ValueObjects.cs); `Range` compact constructor rejects `start > end`; `Quantity_mixed_unit_and_inverted_range_are_rejected_at_runtime`.
- **Kotlin** ✅: runtime `Range<T>` `init` guard throws `DomainException` unless `start <= end` (KotlinRuntime); KotlinParityBatch1Tests.

<a id="ev-t08"></a>

**T08 · Demand-driven VO operators**

- **C#**: `CSharpEmitter.ValueObjects.cs :: WriteScalarOperators, WriteAdditiveOperator`; proven by `OperatorNeedsAnalyzerTests`.
- **TypeScript** ✅: OperatorNeedsAnalyzer; `Value_object_plain_arithmetic_typechecks_under_tsc`.
- **Python** ✅: OperatorNeedsAnalyzer.
- **PHP** ✅: OperatorNeedsAnalyzer.
- **Rust** ✅: OperatorNeedsAnalyzer.
- **Java** ✅: OperatorNeedsAnalyzer.
- **Kotlin** ✅: OperatorNeedsAnalyzer.

<a id="ev-t09"></a>

**T09 · Entities (identity equality)**

- **C#**: `CSharpEmitter.Entities.cs :: EmitEntityAndId, EmitEntity, EmitIdValueObject`; proven by `GeneratedCodeTests`.
- **TypeScript** ✅: `equals` on id, branded id.
- **Python** ✅: `@dataclass(eq=False)` + id-only `__eq__`.
- **PHP** ✅: WriteEntityEquals.
- **Rust** ✅: `PartialEq`/`Hash` on id.
- **Java** ✅: equals/hashCode on id.
- **Kotlin** ✅: WriteIdentityEquality.

<a id="ev-t10"></a>

**T10 · Identity strategies (Guid / natural / sequence / declared)**

- **C#**: `CSharpEmitter.Entities.cs :: EmitIdValueObject; CSharpEmitter.Aggregates.cs :: BuildIdentityStrategies`; proven by `R11IdentityRepositoryTests.All_three_identity_strategies_compile`.
- **TypeScript** ✅: EmitIdType; R8ExplicitIdFactoryTests.
- **Python** ✅: EmitIdType.
- **PHP** ✅: EmitIdType.
- **Rust** ✅: IdBacking; RustAdoptedIdentityHashTests.
- **Java** ✅: DeclaredIdentityValueObjectTests.
- **Kotlin** ✅: `@JvmInline value class` ids.

<a id="ev-t11"></a>

**T11 · Aggregates (root marker, nested types)**

- **C#**: `CSharpEmitter.Aggregates.cs :: EmitAggregate; CSharpEmitter.Runtime.cs :: EmitAggregateRootInterface`; proven by `R13ModulesImportsTests`.
- **TypeScript** ✅: `TypeScriptEmitter.Types.cs` EmitEntity: the root class `implements AggregateRoot<IdType>` (marker in `runtime.ts`, emitted only when the model has an aggregate); `TypeScriptParityBatch1Tests.Aggregate_root_implements_the_AggregateRoot_marker`.
- **Python** ✅: PyRuntime `AggregateRoot` Protocol.
- **PHP** ✅: aggregate roots implement the runtime `AggregateRoot` marker interface; PhpParityBatch1Tests.
- **Rust** 🟡 [#2150](https://github.com/Atypical-Consulting/Koine/issues/2150): nested types recursed, but no `AggregateRoot` marker trait.
- **Java** ✅: The aggregate root entity implements `koine.runtime.AggregateRoot<ID>` (JavaRuntime.AggregateRootSource, JavaEmitter.Entities.cs); `Aggregate_root_implements_the_AggregateRoot_marker_at_runtime`.
- **Kotlin** ✅: `koine.runtime.AggregateRoot<ID>` marker implemented by the root class (KotlinEmitter.Aggregates.cs); KotlinParityBatch1Tests.

<a id="ev-t12"></a>

**T12 · Optimistic concurrency (`versioned`)**

- **C#**: `CSharpEmitter.Entities.cs :: EmitEntity (isVersioned); CSharpEmitter.Runtime.cs :: EmitConcurrencyConflictException`; proven by `R11IdentityRepositoryTests.Versioned_aggregate_and_its_repository_compile`.
- **TypeScript** ✅: root `version` + `advanceVersion()`, `ConcurrencyConflictError` in the infrastructure runtime, and a repository `update`/`remove` that rejects a stale `expectedVersion` (by default the version that repository loaded, so a stale write is caught implicitly as EF's concurrency token does in C#); `TypeScriptParityBatch2Tests.Versioned_aggregate_rejects_a_stale_write_at_runtime`, `Versioned_repository_catches_a_stale_write_without_an_explicit_expected_version`.
- **Python** ✅: `version` + `ConcurrencyConflictError`; Versioned_aggregate_and_repository_typecheck_under_strict.
- **PHP** ✅: `PhpEmitter.Entities.cs :: WriteAssertVersion`; a versioned root carries `version` and `assertVersion()` (throws `ConcurrencyConflictException`); `PhpParityBatch2Tests.Versioned_root_carries_a_version_and_a_concurrency_check`.
- **Rust** ✅: root `version: u64` + `with_version`/`check_version`, `DomainError::ConcurrencyConflict`, and a repository `update`/`remove` that read the version off the aggregate and return `Result`; `RustParityBatch3Tests.Versioned_root_rejects_a_stale_write_at_runtime` (cargo test).
- **Java** ✅: `versioned` root gets `version()`/`assignVersion`; `koine.runtime.ConcurrencyConflictException`, thrown by `update(root, expectedVersion)` of the in-memory repository; `JavaConformanceTests.Versioned_aggregate_rejects_a_stale_update_at_runtime`.
- **Kotlin** ✅: `AggregateDecl.IsVersioned` adds a `var version: Int` token to the root (KotlinEmitter.Entities.cs), the repository contract documents the expected-version check, and `koine.runtime.ConcurrencyConflictException` ships only for models that declare one; proven by `KotlinConformanceTests.Emitted_kotlin_versioned_aggregate_rejects_a_stale_write`.

<a id="ev-t13"></a>

**T13 · Commands (`requires`, `->`, `result`)**

- **C#**: `CSharpEmitter.cs :: WriteCommand, WriteCheckInvariants, BuildEmitStatement`; proven by `R5CommandTests; CommandReturnTests`.
- **TypeScript** ✅: WriteCommand; TypeScriptCommandReturnTests.
- **Python** ✅: ResultHoistRuntimeTests.
- **PHP** ✅: WriteCommand; ResultHoistParityTests.
- **Rust** ✅: Rust_command_returns snapshot.
- **Java** ✅: WriteBehavior; `Result_hoisted_*` conformance.
- **Kotlin** ✅: WriteBehavior; `Result_hoisted_*` conformance.

<a id="ev-t14"></a>

**T14 · Domain events + `emit`**

- **C#**: `CSharpEmitter.cs :: EmitEvent, BuildEmitStatement; CSharpEmitter.Entities.cs :: EmitEntity (DomainEvents / ClearDomainEvents)`; proven by `R6EventTests`.
- **TypeScript** ✅: `_domainEvents` + `clearDomainEvents`.
- **Python** ✅: `_domain_events` + `clear_domain_events`.
- **PHP** ✅: WriteDomainEventsBuffer.
- **Rust** ✅: per-context `DomainEvent` enum + `drain_*`.
- **Java** ✅: `clearDomainEvents()` and `clearIntegrationEvents()` are emitted next to the snapshot accessors (JavaEmitter.Entities.cs); `ClearDomainEvents_empties_the_recorded_events_at_runtime`.
- **Kotlin** ✅: `domainEvents()` plus `clearDomainEvents()` / `clearIntegrationEvents()` (KotlinEmitter.Entities.cs); KotlinParityBatch1Tests.

<a id="ev-t15"></a>

**T15 · State machines (transition guards)**

- **C#**: `CSharpEmitter.cs :: BuildStateMachineConditions, WriteStateMachineGuard`; proven by `R7StateMachineTests.Illegal_transition_throws`.
- **TypeScript** ✅: `BuildStateMachineConditions` port in `WriteCommand`; `TypeScriptParityBatch2Tests.Illegal_transition_throws_at_runtime`.
- **Python** ✅: BuildStateMachineConditions / WriteStateMachineGuard (C# port).
- **PHP** ✅: `PhpEmitter.Behaviors.cs :: BuildStateMachineConditions, WriteStateMachineGuard` (C# port); `PhpParityBatch2Tests.State_machine_rejects_illegal_transitions_and_honours_guards_at_runtime`.
- **Rust** ✅: each literal-target `->` is guarded by `matches!` over its legal source states (and rule guards), returning `Err(InvariantViolation)` before the field changes; `RustParityBatch3Tests.State_machine_guard_returns_err_on_a_disallowed_transition` (cargo test).
- **Java** ✅: JavaEmitter.Behaviors.cs WriteTransitionGuard; Java_state_machine_fixture snapshot.
- **Kotlin** ✅: `WriteTransitionGuard` (KotlinEmitter.Behaviors.cs); `Harness_accepts_state_machine_guards`, KotlinBehaviorsTests.

<a id="ev-t16"></a>

**T16 · Factories (factory-only construction)**

- **C#**: `CSharpEmitter.cs :: WriteFactory, WritePersistenceConstructor`; proven by `R8FactoryTests` (all-args ctor becomes private).
- **TypeScript** ✅: static factory + private ctor.
- **Python** ✅: `@classmethod` factory (Python has no private constructors).
- **PHP** ✅: an entity with a `create` factory gets a private constructor plus a `reconstitute()` static for infrastructure; PhpParityBatch1Tests.
- **Rust** 🟡 [#2153](https://github.com/Atypical-Consulting/Koine/issues/2153): factory OK, but `pub fn new` stays public next to the factory.
- **Java** ✅: An entity that declares a `create` factory emits its all-args constructor `private` (WriteEntityConstructor); `Factory_entity_has_a_private_constructor_at_runtime`.
- **Kotlin** ✅: a factory-bearing entity declares `private constructor` so the companion factory is the only way in; KotlinParityBatch1Tests.

<a id="ev-t17"></a>

**T17 · Specifications**

- **C#**: `CSharpEmitter.Behaviors.cs :: EmitSpecifications (+ spec-body inlining in CSharpExpressionTranslator)`; proven by `R10ServicesTests.Spec_call_as_a_let_body_compiles_and_runs`.
- **TypeScript** ✅: `is<Spec>` functions plus spec references inlined into invariants, commands and other specs via `specBodies` in the translator; `TypeScriptParityBatch1Tests.Spec_references_are_inlined_in_invariants_and_other_specs`.
- **Python** ✅: `<ctx>/specifications.py` of `is_<spec>(target) -> bool` predicates (`PythonEmitter.Specifications.cs`), with spec references inlined into invariants and other specs via `specBodies`; a spec on an imported foreign type resolves its members, and a predicate name two specs would share (only when KOI1007 is downgraded) is suffixed with its target (`is_active_order`); `PythonParityBatch2Tests.Specifications_typecheck_and_accept_or_reject_at_runtime`, `PythonParityBatch2Tests.Colliding_predicate_names_are_suffixed_with_their_target_and_both_stay_callable`.
- **PHP** ✅: a spec call in an expression resolves to `<Ctx>Specifications::is<Spec>($subject)` with the `use` import; PhpParityBatch1Tests.
- **Rust** ✅: RustEmitter.Specifications.cs emits a free `pub fn <spec>(x: &T) -> bool` per spec; bare references inline into invariants and `o.IsLarge()` calls the function; `RustParityBatch3Tests.Specifications_accept_and_reject_at_runtime` (cargo test).
- **Java** ✅: `ShopSpecifications` static predicates (`JavaEmitter.Specifications.cs`); spec calls lower in `JavaExpressionTranslator`; `JavaConformanceTests.Specifications_execute_at_runtime`.
- **Kotlin** ✅: context and aggregate `spec`s emit as boolean extension functions in `<Context>Specifications.kt` (KotlinEmitter.Specifications.cs); a bare spec reference inside an invariant inlines its body and `o.isLarge()` calls resolve in KotlinExpressionTranslator; proven by `KotlinConformanceTests.Emitted_kotlin_specifications_evaluate_and_guard_invariants`.

<a id="ev-t18"></a>

**T18 · Domain services (pure + seam)**

- **C#**: `CSharpEmitter.Behaviors.cs :: EmitService`; proven by `R10ServicesTests.Seam_operation_emits_an_abstract_class`.
- **TypeScript** ✅: TypeScriptServicesSnapshotTests.
- **Python** ✅: plain class when every operation has a body, `ABC` + `@abstractmethod` seams otherwise; Domain_service_is_instantiable_and_seams_are_abstract.
- **PHP** ✅: PhpServicesTests.
- **Rust** ✅: RustEmitter.Services.cs emits a unit struct for pure services and a trait (seams required, pure operations as default methods) when any operation is bodyless; `RustParityBatch3Tests.Domain_service_struct_and_seam_trait_behave_at_runtime` (cargo test).
- **Java** ✅: interface with `default` bodies + abstract seams.
- **Kotlin** ✅: `EmitService` (KotlinEmitter.Cqrs.cs); KotlinCqrsTests, `Harness_accepts_strategic_edge_shapes`.

<a id="ev-t19"></a>

**T19 · Expressions core (arithmetic, strings, `if`, `now`)**

- **C#**: `CSharpExpressionTranslator.cs :: Write, WriteCall, WriteMatch, WriteLet`; proven by `R1ExpressionTests`.
- **TypeScript** ✅: Int truncation, `Instant.now()`.
- **Python** ✅: PythonExpressionTranslator.
- **PHP** ✅: PhpNowBuiltinTests.
- **Rust** ✅: Rust_expressions snapshot.
- **Java** ✅: BigDecimal/DECIMAL128, `Instant.now`.
- **Kotlin** ✅: KotlinExpressionTests.

<a id="ev-t20"></a>

**T20 · Collection ops + lambdas**

- **C#**: `CSharpExpressionTranslator.cs :: WriteCall, WriteSum, WriteMinMax, RenderLambda`; proven by `R2OptionalityTests.Collection_ops_work_on_a_set`.
- **TypeScript** ✅: TypeScriptCollectionOpsTests.
- **Python** ✅: DistinctBy_over_entity_selector_dedupes_by_id_at_runtime.
- **PHP** ✅: DistinctBy_* phpstan facts.
- **Rust** ✅: `distinctBy` lowers to a `HashSet` of projected keys; RustConformanceTests.DistinctBy_invariant_accepts_distinct_and_rejects_duplicate_at_runtime (cargo test).
- **Java** ✅: `distinctBy` lowers to `.map(..).distinct().count() == size()`; JavaConformanceTests.DistinctBy_invariant_accepts_distinct_and_rejects_duplicate_at_runtime (javac + java).
- **Kotlin** ✅: stdlib `distinctBy`.

<a id="ev-t21"></a>

**T21 · Optional narrowing (`??`, `isPresent`, guards)**

- **C#**: `CSharpExpressionTranslator.cs :: IsNarrowedOptionalRead, EnterBoundScope`; proven by `R2OptionalityTests.Guarded_optional_access_is_clean_and_null_safe`.
- **TypeScript** ✅: `Coalesce_reconciles_*`.
- **Python** ✅: `Coalesce_*`.
- **PHP** ✅: `Coalesce_*`.
- **Rust** ✅: TryFindPresenceNarrowing.
- **Java** ✅: `Coalesce_*` facts.
- **Kotlin** ✅: elvis.

<a id="ev-t22"></a>

**T22 · Doc comments & `@deprecated`**

- **C#**: `CSharpEmitter.cs :: WriteXmlDoc, WriteObsolete`; proven by `R4DocsTests.Deprecated_field_emits_Obsolete_on_the_property` (`[Obsolete]`; `@since` is metadata only).
- **TypeScript** ✅: `WriteDoc` appends a `@deprecated <reason>` JSDoc tag for a deprecated type or field; `TypeScriptParityBatch1Tests.Deprecated_type_and_field_emit_the_JSDoc_deprecated_tag`.
- **Python** ✅: docstrings, `@deprecated` (`typing_extensions`) on types and a `.. deprecated::` docstring note on fields; Deprecated_type_warns_at_runtime_and_typechecks.
- **PHP** ✅: `@deprecated("reason")` renders as a PHPDoc `@deprecated` tag on types and members; PhpParityBatch1Tests.
- **Rust** 🟡 [#2157](https://github.com/Atypical-Consulting/Koine/issues/2157): `///` docs, but `Deprecated` is never read.
- **Java** ✅: WriteJavadoc emits a Javadoc `@deprecated` tag plus `@Deprecated` on a deprecated type and member (record components included); `Deprecated_type_and_member_carry_the_Deprecated_annotation_at_runtime`.
- **Kotlin** ✅: `@Deprecated("reason")` on deprecated types and members next to the KDoc; KotlinParityBatch1Tests.

<a id="ev-a01"></a>

**A01 · Repository & Unit of Work contracts**

- **C#**: `CSharpEmitter.Aggregates.cs :: EmitRepository; CSharpEmitter.Cqrs.cs :: EmitUnitOfWork`; proven by `R11IdentityRepositoryTests`.
- **TypeScript** ✅: EmitRepository + UnitOfWork.cs; TypeScriptUnitOfWorkSnapshotTests.
- **Python** ✅: repository Protocol + finders, plus a domain-level per-context `<Context>UnitOfWork` Protocol the infrastructure unit of work implements; Infrastructure_unit_of_work_satisfies_the_domain_contract.
- **PHP** ✅: per-context `<Ctx>UnitOfWork` interface (one repository accessor per aggregate + `commit()`); PhpParityBatch1Tests.
- **Rust** 🟡 [#2158](https://github.com/Atypical-Consulting/Koine/issues/2158): repository trait + finders OK; no per-context unit of work.
- **Java** ✅: A per-context `<Context>UnitOfWork` interface (repository accessors, `enqueue` for a publishing context, `saveChanges`) is emitted in the domain layer (JavaEmitter.Infrastructure.UnitOfWork.cs) and the infrastructure `UnitOfWork` implements it; `Infrastructure_unit_of_work_satisfies_the_domain_contract_at_runtime`.
- **Kotlin** ✅: repository + finders, plus a per-context `UnitOfWork` interface (repository properties, `enqueue` outbox seam, `saveChanges()`); KotlinParityBatch1Tests.

<a id="ev-a02"></a>

**A02 · Application services / use cases**

- **C#**: `CSharpEmitter.Cqrs.cs :: EmitApplicationService`; proven by `R12ApplicationTests`.
- **TypeScript** ✅: `Promise<T>` per use case.
- **Python** ✅: async Protocol.
- **PHP** ✅: sync interface (idiomatic for PHP).
- **Rust** ✅: `trait` with one `async fn` per use case returning `Result<T, DomainError>`; RustSnapshotTests.
- **Java** ✅: `CompletableFuture` per use case.
- **Kotlin** ✅: `suspend fun` use cases on the service interface (KotlinEmitter.Cqrs.cs); KotlinCqrsTests.

<a id="ev-a03"></a>

**A03 · Read models + projection**

- **C#**: `CSharpEmitter.Cqrs.cs :: EmitReadModel`; proven by `R12ApplicationTests.Read_model_projection_using_a_linq_aggregate_compiles`.
- **TypeScript** ✅: `<RM>Projection(src)`.
- **Python** ✅: `to_<rm>(src)`.
- **PHP** ✅: PhpCqrsTests.
- **Rust** ✅: `from_<source>`; Rust_read_models_and_queries snapshot.
- **Java** ✅: record + static `from(Src)`.
- **Kotlin** ✅: `EmitReadModel` with direct and derived fields and a `from` projection; KotlinCqrsTests, `Harness_accepts_read_models_and_queries`.

<a id="ev-a04"></a>

**A04 · Queries + handler seam**

- **C#**: `CSharpEmitter.Cqrs.cs :: EmitQuery, EmitQueryHandlerInterface`; proven by `R12ApplicationTests.Query_handler_runtime_type_is_emitted_once`.
- **TypeScript** ✅: `runtime.ts` gains the generic `QueryHandler<TQuery, TResult>` (only when the model has a query) and each query module a `<Query>Handler` alias; `TypeScriptParityBatch1Tests.Query_emits_the_generic_QueryHandler_seam_and_a_handler_alias`.
- **Python** ✅: PyRuntime `QueryHandler` Protocol.
- **PHP** ✅: runtime `QueryHandler` (emitted once).
- **Rust** ✅: `koine_runtime::QueryHandler<Q>` plus a per-query `<Query>Handler` trait (RustEmitter.Cqrs.cs EmitQuery) fix the output type; proven by RustParityBatch1Tests.Unit_of_work_and_query_handler_seam_behave.
- **Java** ✅: JavaRuntime.QueryHandlerSource + EmitQueryHandler.
- **Kotlin** ✅: query `data class`/`data object` plus a `fun interface` handler over `koine.runtime.QueryHandler`; KotlinCqrsTests.

<a id="ev-a05"></a>

**A05 · Policies**

- **C#**: `CSharpEmitter.Behaviors.cs :: EmitPolicy`; proven by `R10ServicesTests.Policy_emits_a_handler_seam`.
- **TypeScript** ✅: TypeScriptPoliciesSnapshotTests.
- **Python** ✅: Protocol seam.
- **PHP** ✅: PhpPoliciesTests.
- **Rust** ✅: a `<Name>Policy` reactor `trait` per policy (RustEmitter.Policies.cs), the intended reaction in its doc comment; RustParityBatch2Tests.
- **Java** ✅: Java_policy_fixture snapshot.
- **Kotlin** ✅: `EmitPolicy` reactor `fun interface` (KotlinEmitter.Policies.cs); KotlinPoliciesTests.

<a id="ev-a06"></a>

**A06 · Integration events (+ marker)**

- **C#**: `CSharpEmitter.cs :: EmitIntegrationEvent; CSharpEmitter.Runtime.cs :: EmitIntegrationEventInterface`; proven by `R14IntegrationEventsTests.Integration_event_emits_a_record_with_the_runtime_marker`.
- **TypeScript** ✅: readonly class; no marker needed under structural typing.
- **Python** ✅: integration events subclass the `IntegrationEvent` runtime marker (`occurred_on`); Marker_and_handler_typecheck_and_work_at_runtime.
- **PHP** ✅: integration events implement the runtime `IntegrationEvent` marker interface; PhpParityBatch1Tests.
- **Rust** ✅: every integration event implements the runtime `IntegrationEvent` marker trait (emitted only for models that declare one); RustParityBatch2Tests.
- **Java** ✅: Integration-event records implement `koine.runtime.IntegrationEvent` (JavaRuntime.IntegrationEventSource) instead of the sealed `DomainEvent`, and the publish list is typed on the marker; `Integration_event_implements_the_IntegrationEvent_marker_at_runtime`.
- **Kotlin** ✅: integration events implement the `koine.runtime.IntegrationEvent` marker (not `DomainEvent`); publish lists are typed on it; KotlinParityBatch1Tests.

<a id="ev-a07"></a>

**A07 · Publish clause (`IntegrationEvents`)**

- **C#**: `CSharpEmitter.cs :: BuildPublishStatement; CSharpEmitter.Application.cs :: WritePublishRelay`; proven by `R19PublishEmitTests`.
- **TypeScript** ✅: `_integrationEvents`.
- **Python** ✅: R19PublishEmissionTests.
- **PHP** ✅: R19PublishEmissionTests.
- **Rust** ✅: R19PublishEmissionTests.
- **Java** ✅: separate `integrationEvents` list.
- **Kotlin** ✅: separate `_integrationEvents` list.

<a id="ev-a08"></a>

**A08 · Subscribers (`IHandle<Event>`)**

- **C#**: `CSharpEmitter.cs :: EmitIntegrationEventHandler`; proven by `R14IntegrationEventsTests.Subscriber_gets_a_handler_interface_with_a_precise_publisher_using`.
- **TypeScript** ✅: `IHandle<Event>`, publisher-qualified on collision.
- **Python** ✅: one `Handle<Event>` Protocol per `subscribes`, publisher-qualified on a name collision; CrossEmitterSubscriberParityTests.Python_qualifies_the_colliding_subscriber_seams_by_publisher.
- **PHP** ✅: PhpCrossContextTests.
- **Rust** ✅: one `Handle<Event>` trait per `subscribes` over the publisher's `crate::<module>::<Event>`, publisher-qualified on a name collision (RustEmitter.Integration.cs); RustParityBatch2Tests.
- **Java** ✅: `Handle<Pub><Event>` on collision.
- **Kotlin** ✅: `EmitIntegrationEventHandler` seam in the subscribing context (KotlinEmitter.Integration.cs); KotlinPoliciesTests.

<a id="ev-a09"></a>

**A09 · Concrete application layer (`--layers application`)**

- **C#**: `CSharpEmitter.Application.cs :: EmitApplicationLayer, EmitCommandHandler, EmitFactoryHandler, EmitQueryHandler, EmitValidator, EmitDiExtension, WriteDispatchEvents`; proven by `R18CSharpApplicationTests.Application_layer_output_roslyn_compiles`.
- **TypeScript** ✅: `TypeScriptEmitter.Application.cs` EmitApplicationLayer: per-command/factory request + validator + handler (load or create, invoke, save, commit, then dispatch through the runtime `DomainEventDispatcher` seam), concrete query handlers, `I<Service>` implementations and a `register<Context>Application()` wiring function; `TypeScriptParityBatch3Tests.Command_dispatched_through_the_application_handler_mutates_state_and_raises_events`.
- **Python** ✅: `<ctx>/application/handlers.py` of frozen request dataclasses and async command/factory/query handlers (load → run → relay integration events → commit → dispatch domain events through the `DomainEventDispatcher` Protocol), parameter-only validators and a `create_<ctx>_handlers` wiring function (`PythonEmitter.Application.cs`); `PythonParityBatch3Tests.Application_handlers_commit_dispatch_project_and_reject_at_runtime`.
- **PHP** ✅: `PhpEmitter.Application.cs :: EmitApplicationLayer`: per command/factory a `final readonly` request DTO, a runtime-`Validator` for parameter-only preconditions and an invokable handler (load or create, run, save, commit, then dispatch through the runtime `DomainEventDispatcher` seam), runtime-`QueryHandler` query handlers, `<Service>Application` use-case stubs and a `<Ctx>Handlers::create()` wiring bundle; `PhpParityBatch4Tests.Application_handlers_commit_dispatch_project_and_reject_at_runtime` (phpstan `--level max` + `php`).
- **Rust** ✅: `RustEmitter.Application.cs` EmitApplication: per command/factory a request struct, a `Validator` (the parameter-only `requires` rules) and a handler implementing the `Handler` trait's native `async fn handle` (load or create, invoke, save, commit, then dispatch the drained domain events through the `DomainEventDispatcher` seam, all `Result<_, DomainError>`), concrete query handlers, use-case trait implementations and a `<Context>Application` struct lending its unit of work and dispatcher to each handler, in `crate::application::<context>`; `RustParityBatch6Tests.Handlers_commit_then_dispatch_project_and_reject_at_runtime` (cargo test).
- **Java** ✅: `JavaEmitter.Application.cs` EmitApplication: per-command/factory request record + `koine.runtime.Validator` + handler (load or create, invoke, save, relay integration events, commit, then dispatch through the runtime `DomainEventDispatcher` seam), concrete query handlers, service implementations and a `<Context>Application.create` wiring record in the `<context>.application` package; `JavaParityBatch4Tests.Command_dispatched_through_the_application_handler_mutates_state_and_raises_events`.
- **Kotlin** ✅: an `application` package per context (`KotlinEmitter.Application.cs`) of request data classes, parameter-only validator objects and command/factory handlers whose `suspend fun handle` loads or creates the aggregate, runs it, relays integration events to the unit of work, commits, then dispatches domain events through a per-context `DomainEventDispatcher`; concrete `<Q>Handler` implementations, `<Service>Application` stubs and a `<Context>Handlers` wiring class; `KotlinApplicationConformanceTests.Emitted_kotlin_application_handlers_commit_then_dispatch_and_guard_their_requests`.

<a id="ev-s01"></a>

**S01 · Multi-context, `module`s & cross-context refs**

- **C#**: `CSharpEmitter.cs :: Emit (ModelIndex.NamespaceOf(ctx, ModulePath)), FolderFor; UsingCollector.cs`; proven by `R13ModulesImportsTests`.
- **TypeScript** ✅: folder per context/module; relative imports.
- **Python** ✅: module sub-packages.
- **PHP** ✅: `module` types emit under `Koine\<Ctx>\<Module>\<Kind>` (PSR-4 path `src/<Ctx>/<Module>/<Kind>/`) with precise `use` imports; PhpParityBatch1Tests.
- **Rust** ✅: module per context; a `module` nests as `pub mod <module> { use super::*; … }` with a `pub use <module>::*;` re-export, so types stay reachable by bare name; RustParityBatch4Tests.Nested_modules_compile_and_reach_each_other_by_bare_name (cargo test).
- **Java** ✅: `module` types emit into `<base>.<context>.<module>` packages (`RelocateToModule` in JavaEmitter.Support.cs) and every file of such a context star-imports its sibling packages; a foreign context qualifies a module type with its sub-package (`JavaTypeMapper.ModuleSuffix`); events stay in the context package (the sealed `DomainEvent` needs one package). Proven by `JavaParityBatch4Tests.Emitted_module_sub_packages_compile_and_run`.
- **Kotlin** ✅: `module` types emit into `<base>.<context>.<module>` packages (`PackageOfDecl` in KotlinEmitter.Support.cs) and every file of such a context star-imports its sibling packages; events stay in the context package (the sealed `DomainEvent` needs one package). Proven by `KotlinConformanceTests.Emitted_kotlin_module_sub_packages_compile_and_run`.

<a id="ev-s02"></a>

**S02 · Namespace / package remap**

- **C#**: `CSharpEmitter.cs :: RemapNamespaces`; proven by `R16NamespaceMapTests`.
- **TypeScript** ✅: TsEmitterOptionsTests.
- **Python** ✅: PythonPackageMapTests.
- **PHP** ✅: `PhpEmitter.Support.cs :: NamespaceFor` (either layout, #2270); `PhpParityBatch4Tests.Layer_first_honours_the_namespace_map`.
- **Rust** ✅: RustEmitterOptions.RemapModule renames a context module and every cross-context `crate::` path; RustParityBatch2Tests.Module_map_remaps_a_context_module_and_cross_context_paths (cargo check).
- **Java** ✅: JavaEmitterOptions.PackageMap.
- **Kotlin** ✅: `PackageMap` remap proven by a snapshot and `kotlinc`; the base package is set with the reserved `*` key of the namespaces map (`targets.kotlin.namespaces.* = "com.acme"`); KotlinParityBatch1Tests.

<a id="ev-s03"></a>

**S03 · Shared kernel (dedicated kernel namespace)**

- **C#**: `CSharpEmitter.cs :: Emit (index.IsSharedKernelType / KernelNamespaceOfType branch)`; proven by `R14SharedKernelAclTests.A_shared_enum_emits_into_the_kernel_namespace_and_compiles`.
- **TypeScript** ✅: shared-kernel types emit once, by their owning context, into `<A>__<B>/Kernel/` (`TypeScriptEmitter.cs` Emit loop; type resolution runs against the owner context); `TypeScriptParityBatch1Tests.Shared_kernel_types_emit_once_into_a_dedicated_kernel_module`.
- **Python** ✅: a shared type is emitted once into a dedicated `<a>_<b>/kernel/` package that both partners import; Both_partners_import_the_kernel_type_and_typecheck.
- **PHP** ✅: a shared-kernel type is emitted once, by its owner, into `Koine\<A>__<B>\Kernel\<Kind>`, and partners import it from there; PhpParityBatch1Tests.
- **Rust** ✅: a shared-kernel type is declared once, in its owning context's module (a partner's duplicate declaration is dropped), and every other context reaches it through a dedicated `src/<a>__<b>_kernel.rs` module that re-exports it (`pub use crate::<owner>::Currency;`; `RustEmitter.Layout.cs :: KernelModules`, `RustTypeMapper.QualifyTypeNameCore`); `RustParityBatch5Tests.A_shared_kernel_crate_compiles_and_the_partner_uses_the_kernel_type` (cargo test).
- **Java** ✅: Shared-kernel value objects and enums are emitted once into `<base>.<a>__<b>.kernel` (JavaEmitter.Support.cs PackageFor/RelocateToKernel) and referenced through JavaTypeMapper; `Shared_kernel_types_live_in_one_kernel_package_at_runtime`.
- **Kotlin** ✅: a shared-kernel type is emitted once, by its owning context, into `<base>.<a>__<b>.kernel` and referenced fully qualified from every context (`KotlinTypeMapper.QualifyTypeName`); proven by `KotlinConformanceTests.Emitted_kotlin_shared_kernel_package_is_shared_by_both_contexts`.

<a id="ev-s04"></a>

**S04 · ACL translators**

- **C#**: `CSharpEmitter.cs :: EmitAclTranslator`; proven by `R14SharedKernelAclTests.An_acl_relation_emits_a_translator_interface_in_the_downstream_context`.
- **TypeScript** ✅: TypeScriptAclSnapshotTests.
- **Python** ✅: PythonEmitter.Acl.cs.
- **PHP** ✅: PhpContextMapTests.Acl_translator_snapshot.
- **Rust** ✅: one `<Up>To<Down>Translator` trait per ACL relation in the downstream module (RustEmitter.Acl.cs); RustParityBatch2Tests.
- **Java** ✅: Java_acl_fixture snapshot.
- **Kotlin** ✅: `EmitAclTranslators` interface in the downstream context (KotlinEmitter.Acl.cs); KotlinAclTests.

<a id="ev-o01"></a>

**O01 · Infrastructure: repositories + unit of work**

- **C#**: `CSharpEmitter.Infrastructure.cs :: EmitInfrastructure, EmitDbContext; CSharpEmitter.Infrastructure.Repositories.cs :: EmitRepositoryImpl, WriteFinderImpl, EmitUnitOfWorkImpl`; proven by `R18CSharpInfrastructureTests.Round_trip_harness_persists_and_reloads_a_simple_aggregate` (EF Core).
- **TypeScript** ✅: in-memory `AggregateStore` behind an injectable seam (dependency-light by design, #241).
- **Python** ✅: in-memory store behind an injectable seam (by design, #241).
- **PHP** ✅: under `--layers infrastructure`, `InMemory<Root>Repository` per aggregate over an injectable `AggregateStore` (runtime `InMemoryStore` by default; finders realized as in-memory queries; a versioned root rejects a stale `update`/`remove`) and a concrete `UnitOfWork` (dependency-light by design, no ORM); `PhpEmitter.Infrastructure.cs`, PhpParityBatch5Tests.
- **Rust** ✅: under `--layers infrastructure` (which implies `application`), per context an `InMemory<Root>Repository` implementing each repository trait (finders as value-equality filters; a versioned root checks and bumps its version) and an `InMemory<Ctx>UnitOfWork` whose `commit` records the state `rollback` restores; std only, no ORM (RustEmitter.Infrastructure.cs). `RustParityBatch7Tests.Infrastructure_layer_persists_relays_validates_and_rolls_back_at_runtime` (cargo test).
- **Java** ✅: in-memory repos + UnitOfWork (by design, #1090/#1726).
- **Kotlin** ✅: under `--layers infrastructure`, an `InMemory<Root>Repository` per root over an injectable `koine.runtime.AggregateStore` (finders realized; a versioned root's writes check the loaded version) and an `InMemoryUnitOfWork` implementing the domain `UnitOfWork` (`KotlinEmitter.Infrastructure.cs`); `KotlinInfrastructureConformanceTests.Emitted_kotlin_repositories_unit_of_work_and_outbox_run`.

<a id="ev-o02"></a>

**O02 · Infrastructure: transactional outbox**

- **C#**: `CSharpEmitter.Infrastructure.Outbox.cs :: EmitOutboxMessage, EmitIntegrationEventDispatcher`; proven by `R18CSharpInfrastructureTests.Publishing_context_emits_outbox_and_dispatcher`.
- **TypeScript** ✅: Infrastructure.Outbox.cs.
- **Python** ✅: Infrastructure.Outbox.cs.
- **PHP** ✅: a publishing context's `UnitOfWork` takes an `OutboxStore`; `enqueue()` + `commit()` write each integration event as an `OutboxMessage`, and `IntegrationEventDispatcher::dispatchPending()` drains them to the `IntegrationEventHandler` seam; `PhpEmitter.Infrastructure.Outbox.cs`, PhpParityBatch5Tests.
- **Rust** ✅: a publishing context's repositories take the integration events off each saved aggregate and the unit of work's `commit` writes them as `OutboxMessage` rows into an in-memory `Outbox`; an `IntegrationEventDispatcher` drains the pending rows through an `IntegrationEventHandler` (at-least-once); RustParityBatch7Tests (cargo test).
- **Java** ✅: outbox + IntegrationEventDispatcher.
- **Kotlin** ✅: `InMemoryUnitOfWork.saveChanges()` appends each enqueued integration event to a `koine.runtime.OutboxStore` as an `OutboxMessage`, drained by a per-context `IntegrationEventDispatcher` into an `IntegrationEventHandler` (`KotlinEmitter.Infrastructure.Outbox.cs`); `KotlinInfrastructureConformanceTests.Emitted_kotlin_repositories_unit_of_work_and_outbox_run` asserts the relay and the retry after a failed delivery.

<a id="ev-o03"></a>

**O03 · Infrastructure: pipeline behaviors + composition root**

- **C#**: `CSharpEmitter.Application.cs :: EmitValidationBehavior, EmitTransactionBehavior; CSharpEmitter.Infrastructure.cs :: EmitServiceCollectionExtension`; proven by `R18CSharpInfrastructureTests.Di_extension_registers_dbcontext_repositories_uow_and_dispatcher`.
- **TypeScript** ✅: Infrastructure.Behaviors.cs + composition root.
- **Python** ✅: behaviors + provider.
- **PHP** ✅: under `--layers infrastructure`, per context `ValidationBehavior`, `TransactionBehavior` and a `<Ctx>Infrastructure::compose()` composition root over the unit of work (the emitted `UnitOfWork` or the caller's), with `PipelineBehavior`/`Validator`/`ValidationException` in the runtime; PhpParityBatch3Tests.
- **Rust** ✅: per context `ValidationBehavior` (fails with `DomainError::Invalid` before the handler runs) and `TransactionBehavior` (rolls the unit of work back when the handler fails; the handlers already commit) decorating any `Handler`, plus a `<ctx>_infrastructure()` composition root wiring the `<Ctx>Application` over the in-memory unit of work; RustParityBatch7Tests (cargo test).
- **Java** ✅: Infrastructure.Behaviors.cs + `<Ctx>Infrastructure.create()`.
- **Kotlin** ✅: a suspend `PipelineBehavior` `fun interface`, `ValidationBehavior` and `pipeline` composer in the runtime, a per-context `TransactionBehavior`, and a `<Ctx>Infrastructure` composition root with in-memory defaults (`KotlinEmitter.Infrastructure.Behaviors.cs`); `KotlinInfrastructureConformanceTests.Emitted_kotlin_composition_root_runs_requests_through_the_pipeline_behaviors`.

<a id="ev-o04"></a>

**O04 · API layer (`--layers api`, `@route`/`@auth`)**

- **C#**: `CSharpEmitter.Api.cs :: EmitApiLayer, WriteCommandEndpoint, WriteFactoryEndpoint, WriteQueryEndpoint (routes from Koine.Emit.Common/RouteDerivation.cs)`; proven by `R18CSharpApplicationTests.Api_layer_annotated_output_compiles`.
- **TypeScript** ✅: `TypeScriptEmitter.Api.cs` EmitApiLayer: per context, `api/<Context>Routes.ts` exports a framework-free route table (verb, path, `@auth` role from `RouteDerivation`) whose routes decode the request (route values win over the body), run its validator and call the application handler; the runtime's `dispatchApi` maps 401/403, 400 and 404; `TypeScriptParityBatch3Tests.Request_routed_through_the_api_reaches_the_handler_and_maps_400_and_404`, `Annotated_route_binds_the_identity_from_the_path_and_enforces_its_role`.
- **Python** ✅: `<ctx>/api/router.py`: `create_<ctx>_router(handlers)` returns one FastAPI `APIRouter` with an endpoint per application handler, verb/path/auth from `RouteDerivation` (`@route`/`@get`…, `@auth` as `Depends(require_role("<role>"))`), registered via `add_api_route`; a query's criteria are the endpoint's own parameters; `{token}` path segments are matched, not rebound (`PythonEmitter.Api.cs`); `PythonParityBatch3Tests.Api_router_binds_verbs_paths_and_auth_to_the_handlers_at_runtime`.
- **PHP** ❌ [#2142](https://github.com/Atypical-Consulting/Koine/issues/2142): none.
- **Rust** ❌ [#2172](https://github.com/Atypical-Consulting/Koine/issues/2172): none; route annotations ignored.
- **Java** ✅: `JavaEmitter.Api.cs` EmitApiLayer: per context, `<ctx>.api.<Context>Routes.routes(app)` returns a framework-free route table (verb, path, `@auth` role from `RouteDerivation`) whose routes decode the request from the parsed JSON tree (route values win over the body), run its validator and call the application handler; the runtime's `KoineApi.dispatch` maps 401/403, 400 and 404, and any HTTP stack (Spring, Javalin, the JDK's `com.sun.net.httpserver`) mounts it; `JavaParityBatch5Tests.Request_routed_through_the_api_reaches_the_handler_and_maps_400_and_404`, `Annotated_route_binds_the_identity_from_the_path_and_enforces_its_role` (javac + java).
- **Kotlin** ❌ [#2214](https://github.com/Atypical-Consulting/Koine/issues/2214): none.

<a id="ev-o05"></a>

**O05 · Realtime layer (`--layers realtime`)**

- **C#**: `CSharpEmitter.Realtime.cs :: EmitRealtimeLayer`; proven by `R18CSharpRealtimeTests.Realtime_layer_output_compiles` (shipped; follow-ups in #2084).
- **TypeScript** ✅: `TypeScriptEmitter.Realtime.cs` EmitRealtimeLayer: a typed `<Context>RealtimeClient` contract, a hub joining/leaving a connection to an aggregate group, and a broadcaster implementing the application layer's `DomainEventDispatcher`, all over the runtime `RealtimeTransport` seam (no framework); `TypeScriptParityBatch3Tests.Committed_event_is_broadcast_to_its_aggregate_group`.
- **Python** ✅: `<ctx>/realtime/broadcaster.py`: an `<agg>_group(id)` helper per aggregate and a `<Ctx>RealtimeBroadcaster` satisfying the application `DomainEventDispatcher`, pushing each event that carries its aggregate identity to that group over the framework-free `koine_realtime.ConnectionManager` (any connection with an async `send_json`, e.g. a FastAPI `WebSocket`) (`PythonEmitter.Realtime.cs`); `PythonParityBatch3Tests.Realtime_broadcaster_pushes_committed_events_to_the_aggregate_group_only`.
- **PHP** ❌ [#2143](https://github.com/Atypical-Consulting/Koine/issues/2143): none.
- **Rust** ❌ [#2173](https://github.com/Atypical-Consulting/Koine/issues/2173): none.
- **Java** ✅: `JavaEmitter.Realtime.cs` EmitRealtimeLayer: per context, `<ctx>.realtime` holds a typed `<Context>RealtimeClient` contract, a `<Context>RealtimeHub` joining/leaving a connection to an aggregate group, and a `<Context>RealtimeBroadcaster` implementing the application layer's `DomainEventDispatcher`, all over the runtime `RealtimeTransport` seam (no framework); `JavaParityBatch5Tests.Committed_event_is_broadcast_to_its_aggregate_group` (javac + java).
- **Kotlin** ❌ [#2215](https://github.com/Atypical-Consulting/Koine/issues/2215): none.

<a id="ev-o06"></a>

**O06 · Layer-first layout + arch test**

- **C#**: `CSharpEmitter.cs :: LayerNs, KindForFolder; CSharpEmitter.ArchTest.cs :: EmitArchTest`; proven by `R18CSharpLayoutTests.Arch_test_fails_when_a_domain_type_references_an_outer_layer` (shipped; follow-ups in #2087).
- **TypeScript** ✅: `--layout layerFirst` puts files under `domain/` and `infrastructure/`; `--emit-arch-test` adds a `.dependency-cruiser.cjs` rule (not combined with a module map); `TypeScriptParityBatch2Tests.Layer_first_domain_modules_never_import_the_infrastructure_layer`.
- **Python** ✅: `--layout layerFirst` roots the tree as `domain/<ctx>/…` and `infrastructure/<ctx>/…` (`PythonEmitter.Support.cs :: ModuleDottedFor`); `--emit-arch-test` adds a dependency-free `tests/test_layer_boundaries.py` that fails when a `domain/` module imports an outer layer; `PythonParityBatch2Tests.Layer_first_typechecks_and_the_arch_test_passes_then_fails_on_a_violation`. The Python target has no application layer, so there is no `application/` root.
- **PHP** ✅: `--layout layerFirst` emits `src/Domain/<Ctx>/<Kind>/…`, `src/Application/<Ctx>/…` and `src/Infrastructure/<Ctx>/…` (namespaces `Koine\Domain\…`), and `--emit-arch-test` adds a `deptrac.yaml` forbidding Domain from depending on the outer layers; a context remapped by `targets.php.namespaces` keeps its remapped namespaces and only its files move (#2270); PhpParityBatch3Tests, `PhpParityBatch4Tests.Layer_first_honours_the_namespace_map`.
- **Rust** ✅: `--layout layerFirst` homes every context under `src/domain/<ctx>.rs` (a `src/domain/mod.rs` declares them, cross-context paths read `crate::domain::<ctx>::T`); `--emit-arch-test` adds a dependency-free cargo integration test `tests/layers.rs` that scans `src/domain/` and fails when a domain module references `crate::application`, `infrastructure`, `api` or `realtime` (and a self-check proves the scanner flags a violation); `RustParityBatch5Tests.The_arch_test_fails_when_a_domain_module_references_an_outer_layer` runs it clean, then against a planted violation. The Rust target has no outer layers yet, so only `domain/` exists.
- **Java** ✅: `--layout layerFirst` roots the tree by layer (`<base>.domain.<ctx>`, `<base>.infrastructure.<ctx>`; a remapped package gets the layer inserted before its context segment, `JavaEmitter.Support.cs :: PackageForLayer`); `--emit-arch-test` adds a dependency-free `LayerBoundaryTest` (reflection over every generated domain type) that fails when one references an infrastructure type; `JavaParityBatch3Tests.Layer_first_compiles_and_the_arch_test_passes_then_fails_on_a_violation`. The Java target has no separate application layer, so there is no `application` root.
- **Kotlin** ✅: `--layout layerFirst` homes every context under `<base>.domain.<context>` (a remapped context gets a trailing `.domain`), so a file lands in `koine/generated/domain/<ctx>/` (`KotlinEmitter.Support.cs :: PackageFor`); `--emit-arch-test` adds a dependency-free `tests/LayerBoundaryTest.kt` (`KotlinEmitter.Layout.cs :: EmitArchTest`) that scans the `.kt` sources and fails when a domain file references the `application`, `infrastructure`, `api` or `realtime` package; `KotlinConformanceTests.Emitted_kotlin_layer_first_arch_test_fails_when_a_domain_type_references_an_outer_layer` runs it clean, then against a planted violation. The opt-in application and infrastructure layers land in `koine/generated/application/<ctx>/` and `koine/generated/infrastructure/<ctx>/`.

<a id="ev-o07"></a>

**O07 · Reference-only emit & source maps**

- **C#**: `CSharpEmitter.cs :: RefOnly, WriteRefStubBlockBody; Assemble (#line source maps)`; proven by `ReferenceOnlyEmitTests.CSharp_referenceOnly_output_roslyn_compiles; CliBuildSourceMapsTests`.
- **TypeScript** ✅: RefOnly stubs + SourceMapV3; TypeScriptRefOnlyTests.
- **Python** ✅: reference-only keeps declarations and turns every function body into `raise NotImplementedError` (`PythonEmitter.ReferenceOnly.cs :: StubBodies`), so the tree stays importable and `mypy --strict`-clean; source maps add a Source Map v3 `<module>.py.map` sidecar and a `SourceMap` segment per type module; `PythonParityBatch2Tests.Reference_only_typechecks_and_stubs_throw_when_called`.
- **PHP** ✅: `--reference-only` keeps every declaration and replaces each method body with `throw new \LogicException('reference-only')` (constructors keep their property assignments); `--source-maps` adds a Source Map v3 `<File>.php.map` sidecar per type file and `EmittedFile.SourceMap`; PhpParityBatch3Tests.
- **Rust** ✅: reference-only keeps every declaration, signature, constructor (`new` still runs its invariants), one-line accessor, enum and trait impl, and turns the body of every `&mut self` behavior, multi-line `self` method (derived members) and public specification into `todo!("reference-only")` (`RustEmitter.Layout.cs :: StubBodies`; `koine_runtime.rs` keeps its real bodies), so the crate still compiles; source maps add a Source Map v3 `<module>.rs.map` sidecar and a `SourceMap` segment per type; `RustParityBatch5Tests.A_reference_only_crate_compiles_keeps_constructor_invariants_and_stubs_behaviors` (cargo test).
- **Java** ✅: reference-only keeps declarations and turns every method/constructor body into `throw new UnsupportedOperationException("reference-only")` (`JavaEmitter.ReferenceOnly.cs :: StubBodies`; plain field getters and the `koine.runtime` files stay real), so the tree still compiles; source maps add a Source Map v3 `<Type>.java.map` sidecar and a `SourceMap` segment per type file; `JavaParityBatch3Tests.Reference_only_compiles_and_stubs_throw_when_called`.
- **Kotlin** ✅: reference-only keeps declarations and KDoc but turns every function body, expression body and `get() =` into `TODO("reference-only")` and empties `init` invariant blocks (`KotlinEmitter.Layout.cs :: StubBodies`; the `koine.runtime` files keep their real bodies); source maps add a Source Map v3 `<File>.kt.map` sidecar and a `SourceMap` segment per type file; `KotlinConformanceTests.Emitted_kotlin_reference_only_compiles_and_every_stub_throws`.

<a id="ev-q01"></a>

**Q01 · Snapshot coverage**

- **C#**: Emit/CSharp/EmitterSnapshotTests (11 snapshots).
- **TypeScript** ✅: 11 verified snapshots.
- **Python** ✅: 4 verified snapshots.
- **PHP** ✅: 7 + 6 verified snapshots.
- **Rust** ✅: 13 verified snapshots.
- **Java** ✅: 7 verified snapshots.
- **Kotlin** ✅: 7 verified snapshots.

<a id="ev-q02"></a>

**Q02 · Real-toolchain conformance**

- **C#**: TestSupport.Compile -> Koine.Execution.GeneratedAssemblyCompiler (in-memory Roslyn, executed via reflection) (in-memory Roslyn, executed).
- **TypeScript** ✅: ~60 `tsc --strict` facts + `node` runs; CrossEmitterConformanceTests.
- **Python** ✅: `mypy --strict` + runtime execution.
- **PHP** ✅: `phpstan --level max` + `php` runs.
- **Rust** ✅: `cargo check` + `cargo test`.
- **Java** ✅: `javac --release 17` plus `java` runs of a driver (`TestSupport.RunJava`); `JavaConformanceTests.Emitted_java_executes_invariants_guards_and_distinctBy`.
- **Kotlin** ✅: every emitted tree is compiled with `kotlinc -include-runtime` and EXECUTED with `java -cp` (`TestSupport.RunKotlin`); `KotlinConformanceTests.Emitted_kotlin_executes_invariants_and_command_guards` asserts the invariant and command-guard rejections at runtime.

<a id="ev-q03"></a>

**Q03 · Template coverage**

- **C#**: TemplatesValidationTests.Template_emits_csharp_that_compiles (theory over every template) (every template, Roslyn).
- **TypeScript** ✅: `TypeScriptParityBatch1Tests.Template_emits_typescript_that_typechecks` runs `tsc --strict` over every template folder (theory over `TemplatesValidationTests.TemplateFolders`).
- **Python** ✅: every template is emitted and type-checked with `mypy --strict`; Template_emits_python_that_typechecks.
- **PHP** ✅: `PhpConformanceTests.Template_emits_php_that_typechecks` runs `php -l` + `phpstan --level max` over every template folder (theory over `TemplatesValidationTests.TemplateFolders`).
- **Rust** ✅: every template is cargo-checked (starters, pizzeria, ticketing); RustSnapshotTests.Rust_ticketing_template_compiles.
- **Java** ✅: JavaConformanceTests.Template_emits_java_that_compiles over every template.
- **Kotlin** ✅: `Template_emits_kotlin_that_compiles` is a theory over every template folder (KotlinConformanceTests).

## Keeping this page honest

When a PR closes one of the linked issues, it flips the cell to ✅, updates the evidence note and the counts above, and ticks the item in the epic. A new construct or layer added to C# gets a new row here with a ❌ (and an issue) for every target that does not emit it yet.

## See also

- [Feature catalogue](/Koine/guides/feature-catalogue/): every construct, its `.koi` syntax and the C# it emits.
- [CLI reference](/Koine/guides/cli/): `--target`, `--layers` and the per-target infrastructure layers.
- [Invariants: bounded evaluation](/Koine/reference/invariants/#bounded-evaluation-redos-hardening): how each target honours the regex match budget.
