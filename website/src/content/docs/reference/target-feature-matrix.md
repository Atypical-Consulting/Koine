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
| **TypeScript** | 32 | 7 | 0 | 6 | 0 | 71% |
| **Python** | 32 | 6 | 0 | 7 | 0 | 71% |
| **PHP** | 25 | 11 | 0 | 9 | 0 | 56% |
| **Rust** | 16 | 13 | 0 | 16 | 0 | 36% |
| **Java** | 26 | 12 | 0 | 7 | 0 | 58% |
| **Kotlin** | 13 | 14 | 8 | 10 | 0 | 29% |

Counts are over the 45 rows below. In short: **C#** is complete (two layers carry open follow-ups). **TypeScript**, **Python** and **Java** cover the tactical core, CQRS and the dependency-light infrastructure layer, and miss the application, API, realtime and layout layers. **PHP** covers the tactical core and CQRS but no infrastructure. **Rust** covers the tactical core only: services, policies, subscribers and ACL are dropped. **Kotlin** covers the tactical core, and its strategic/CQRS layer is in review in [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065).

## Tactical

| ID | Feature | C# | TypeScript | Python | PHP | Rust | Java | Kotlin |
|---|---|:-:|:-:|:-:|:-:|:-:|:-:|:-:|
| [T01](#ev-t01) | Value objects | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T02](#ev-t02) | Field typing, defaults, optional `T?` | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T03](#ev-t03) | Collection fields (`List`/`Set`/`Map`) | ✅ | 🟡 [#2100](https://github.com/Atypical-Consulting/Koine/issues/2100) | ✅ | 🟡 [#2127](https://github.com/Atypical-Consulting/Koine/issues/2127) | ✅ | ✅ | ✅ |
| [T04](#ev-t04) | Invariants (range, `when`, `matches` + ReDoS bound) | ✅ | ✅ | ✅ | ✅ | ✅ | 🟡 [#2177](https://github.com/Atypical-Consulting/Koine/issues/2177) | 🟡 [#2196](https://github.com/Atypical-Consulting/Koine/issues/2196) |
| [T05](#ev-t05) | Derived members | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T06](#ev-t06) | Smart enums (+ associated data) | ✅ | ✅ | ✅ | ✅ | 🟡 [#2148](https://github.com/Atypical-Consulting/Koine/issues/2148) | ✅ | 🟡 [#2197](https://github.com/Atypical-Consulting/Koine/issues/2197) |
| [T07](#ev-t07) | Quantity & `Range<T>` | ✅ | ✅ | ✅ | ✅ | 🟡 [#2149](https://github.com/Atypical-Consulting/Koine/issues/2149) | 🟡 [#2178](https://github.com/Atypical-Consulting/Koine/issues/2178) | 🟡 [#2198](https://github.com/Atypical-Consulting/Koine/issues/2198) |
| [T08](#ev-t08) | Demand-driven VO operators | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T09](#ev-t09) | Entities (identity equality) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T10](#ev-t10) | Identity strategies (Guid / natural / sequence / declared) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T11](#ev-t11) | Aggregates (root marker, nested types) | ✅ | 🟡 [#2101](https://github.com/Atypical-Consulting/Koine/issues/2101) | ✅ | 🟡 [#2128](https://github.com/Atypical-Consulting/Koine/issues/2128) | 🟡 [#2150](https://github.com/Atypical-Consulting/Koine/issues/2150) | 🟡 [#2179](https://github.com/Atypical-Consulting/Koine/issues/2179) | 🟡 [#2199](https://github.com/Atypical-Consulting/Koine/issues/2199) |
| [T12](#ev-t12) | Optimistic concurrency (`versioned`) | ✅ | ❌ [#2102](https://github.com/Atypical-Consulting/Koine/issues/2102) | ✅ | 🟡 [#2129](https://github.com/Atypical-Consulting/Koine/issues/2129) | ❌ [#2151](https://github.com/Atypical-Consulting/Koine/issues/2151) | ❌ [#2180](https://github.com/Atypical-Consulting/Koine/issues/2180) | ❌ [#2200](https://github.com/Atypical-Consulting/Koine/issues/2200) |
| [T13](#ev-t13) | Commands (`requires`, `->`, `result`) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T14](#ev-t14) | Domain events + `emit` | ✅ | ✅ | ✅ | ✅ | ✅ | 🟡 [#2181](https://github.com/Atypical-Consulting/Koine/issues/2181) | 🟡 [#2201](https://github.com/Atypical-Consulting/Koine/issues/2201) |
| [T15](#ev-t15) | State machines (transition guards) | ✅ | ❌ [#2103](https://github.com/Atypical-Consulting/Koine/issues/2103) | ✅ | ❌ [#2130](https://github.com/Atypical-Consulting/Koine/issues/2130) | ❌ [#2152](https://github.com/Atypical-Consulting/Koine/issues/2152) | ✅ | 🟡 [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065) |
| [T16](#ev-t16) | Factories (factory-only construction) | ✅ | ✅ | ✅ | 🟡 [#2131](https://github.com/Atypical-Consulting/Koine/issues/2131) | 🟡 [#2153](https://github.com/Atypical-Consulting/Koine/issues/2153) | 🟡 [#2182](https://github.com/Atypical-Consulting/Koine/issues/2182) | 🟡 [#2202](https://github.com/Atypical-Consulting/Koine/issues/2202) |
| [T17](#ev-t17) | Specifications | ✅ | 🟡 [#2104](https://github.com/Atypical-Consulting/Koine/issues/2104) | ❌ [#2113](https://github.com/Atypical-Consulting/Koine/issues/2113) | 🟡 [#2132](https://github.com/Atypical-Consulting/Koine/issues/2132) | ❌ [#2154](https://github.com/Atypical-Consulting/Koine/issues/2154) | ❌ [#2183](https://github.com/Atypical-Consulting/Koine/issues/2183) | ❌ [#2203](https://github.com/Atypical-Consulting/Koine/issues/2203) |
| [T18](#ev-t18) | Domain services (pure + seam) | ✅ | ✅ | 🟡 [#2114](https://github.com/Atypical-Consulting/Koine/issues/2114) | ✅ | ❌ [#2155](https://github.com/Atypical-Consulting/Koine/issues/2155) | ✅ | 🟡 [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065) |
| [T19](#ev-t19) | Expressions core (arithmetic, strings, `if`, `now`) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T20](#ev-t20) | Collection ops + lambdas | ✅ | ✅ | ✅ | ✅ | 🟡 [#2156](https://github.com/Atypical-Consulting/Koine/issues/2156) | 🟡 [#2184](https://github.com/Atypical-Consulting/Koine/issues/2184) | ✅ |
| [T21](#ev-t21) | Optional narrowing (`??`, `isPresent`, guards) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [T22](#ev-t22) | Doc comments & `@deprecated` | ✅ | 🟡 [#2105](https://github.com/Atypical-Consulting/Koine/issues/2105) | 🟡 [#2115](https://github.com/Atypical-Consulting/Koine/issues/2115) | 🟡 [#2133](https://github.com/Atypical-Consulting/Koine/issues/2133) | 🟡 [#2157](https://github.com/Atypical-Consulting/Koine/issues/2157) | 🟡 [#2185](https://github.com/Atypical-Consulting/Koine/issues/2185) | 🟡 [#2204](https://github.com/Atypical-Consulting/Koine/issues/2204) |

## Application / CQRS

| ID | Feature | C# | TypeScript | Python | PHP | Rust | Java | Kotlin |
|---|---|:-:|:-:|:-:|:-:|:-:|:-:|:-:|
| [A01](#ev-a01) | Repository & Unit of Work contracts | ✅ | ✅ | 🟡 [#2116](https://github.com/Atypical-Consulting/Koine/issues/2116) | 🟡 [#2134](https://github.com/Atypical-Consulting/Koine/issues/2134) | 🟡 [#2158](https://github.com/Atypical-Consulting/Koine/issues/2158) | 🟡 [#2186](https://github.com/Atypical-Consulting/Koine/issues/2186) | 🟡 [#2205](https://github.com/Atypical-Consulting/Koine/issues/2205) |
| [A02](#ev-a02) | Application services / use cases | ✅ | ✅ | ✅ | ✅ | ❌ [#2159](https://github.com/Atypical-Consulting/Koine/issues/2159) | ✅ | 🟡 [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065) |
| [A03](#ev-a03) | Read models + projection | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | 🟡 [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065) |
| [A04](#ev-a04) | Queries + handler seam | ✅ | 🟡 [#2106](https://github.com/Atypical-Consulting/Koine/issues/2106) | ✅ | ✅ | 🟡 [#2160](https://github.com/Atypical-Consulting/Koine/issues/2160) | ✅ | 🟡 [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065) |
| [A05](#ev-a05) | Policies | ✅ | ✅ | ✅ | ✅ | ❌ [#2161](https://github.com/Atypical-Consulting/Koine/issues/2161) | ✅ | 🟡 [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065) |
| [A06](#ev-a06) | Integration events (+ marker) | ✅ | ✅ | 🟡 [#2117](https://github.com/Atypical-Consulting/Koine/issues/2117) | 🟡 [#2135](https://github.com/Atypical-Consulting/Koine/issues/2135) | 🟡 [#2162](https://github.com/Atypical-Consulting/Koine/issues/2162) | 🟡 [#2187](https://github.com/Atypical-Consulting/Koine/issues/2187) | 🟡 [#2206](https://github.com/Atypical-Consulting/Koine/issues/2206) |
| [A07](#ev-a07) | Publish clause (`IntegrationEvents`) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [A08](#ev-a08) | Subscribers (`IHandle<Event>`) | ✅ | ✅ | ❌ [#2118](https://github.com/Atypical-Consulting/Koine/issues/2118) | ✅ | ❌ [#2163](https://github.com/Atypical-Consulting/Koine/issues/2163) | ✅ | 🟡 [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065) |
| [A09](#ev-a09) | Concrete application layer (`--layers application`) | ✅ | ❌ [#2107](https://github.com/Atypical-Consulting/Koine/issues/2107) | ❌ [#2119](https://github.com/Atypical-Consulting/Koine/issues/2119) | ❌ [#2136](https://github.com/Atypical-Consulting/Koine/issues/2136) | ❌ [#2164](https://github.com/Atypical-Consulting/Koine/issues/2164) | ❌ [#2188](https://github.com/Atypical-Consulting/Koine/issues/2188) | ❌ [#2207](https://github.com/Atypical-Consulting/Koine/issues/2207) |

## Strategic

| ID | Feature | C# | TypeScript | Python | PHP | Rust | Java | Kotlin |
|---|---|:-:|:-:|:-:|:-:|:-:|:-:|:-:|
| [S01](#ev-s01) | Multi-context, `module`s & cross-context refs | ✅ | ✅ | ✅ | 🟡 [#2137](https://github.com/Atypical-Consulting/Koine/issues/2137) | 🟡 [#2165](https://github.com/Atypical-Consulting/Koine/issues/2165) | 🟡 [#2189](https://github.com/Atypical-Consulting/Koine/issues/2189) | 🟡 [#2208](https://github.com/Atypical-Consulting/Koine/issues/2208) |
| [S02](#ev-s02) | Namespace / package remap | ✅ | ✅ | ✅ | ✅ | 🟡 [#2166](https://github.com/Atypical-Consulting/Koine/issues/2166) | ✅ | 🟡 [#2209](https://github.com/Atypical-Consulting/Koine/issues/2209) |
| [S03](#ev-s03) | Shared kernel (dedicated kernel namespace) | ✅ | 🟡 [#2108](https://github.com/Atypical-Consulting/Koine/issues/2108) | 🟡 [#2120](https://github.com/Atypical-Consulting/Koine/issues/2120) | 🟡 [#2138](https://github.com/Atypical-Consulting/Koine/issues/2138) | 🟡 [#2167](https://github.com/Atypical-Consulting/Koine/issues/2167) | 🟡 [#2190](https://github.com/Atypical-Consulting/Koine/issues/2190) | 🟡 [#2210](https://github.com/Atypical-Consulting/Koine/issues/2210) |
| [S04](#ev-s04) | ACL translators | ✅ | ✅ | ✅ | ✅ | ❌ [#2168](https://github.com/Atypical-Consulting/Koine/issues/2168) | ✅ | 🟡 [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065) |

## Outer layers

| ID | Feature | C# | TypeScript | Python | PHP | Rust | Java | Kotlin |
|---|---|:-:|:-:|:-:|:-:|:-:|:-:|:-:|
| [O01](#ev-o01) | Infrastructure: repositories + unit of work | ✅ | ✅ | ✅ | ❌ [#2139](https://github.com/Atypical-Consulting/Koine/issues/2139) | ❌ [#2169](https://github.com/Atypical-Consulting/Koine/issues/2169) | ✅ | ❌ [#2211](https://github.com/Atypical-Consulting/Koine/issues/2211) |
| [O02](#ev-o02) | Infrastructure: transactional outbox | ✅ | ✅ | ✅ | ❌ [#2140](https://github.com/Atypical-Consulting/Koine/issues/2140) | ❌ [#2170](https://github.com/Atypical-Consulting/Koine/issues/2170) | ✅ | ❌ [#2212](https://github.com/Atypical-Consulting/Koine/issues/2212) |
| [O03](#ev-o03) | Infrastructure: pipeline behaviors + composition root | ✅ | ✅ | ✅ | ❌ [#2141](https://github.com/Atypical-Consulting/Koine/issues/2141) | ❌ [#2171](https://github.com/Atypical-Consulting/Koine/issues/2171) | ✅ | ❌ [#2213](https://github.com/Atypical-Consulting/Koine/issues/2213) |
| [O04](#ev-o04) | API layer (`--layers api`, `@route`/`@auth`) | ✅ | ❌ [#2109](https://github.com/Atypical-Consulting/Koine/issues/2109) | ❌ [#2121](https://github.com/Atypical-Consulting/Koine/issues/2121) | ❌ [#2142](https://github.com/Atypical-Consulting/Koine/issues/2142) | ❌ [#2172](https://github.com/Atypical-Consulting/Koine/issues/2172) | ❌ [#2191](https://github.com/Atypical-Consulting/Koine/issues/2191) | ❌ [#2214](https://github.com/Atypical-Consulting/Koine/issues/2214) |
| [O05](#ev-o05) | Realtime layer (`--layers realtime`) | 🟡 [#2084](https://github.com/Atypical-Consulting/Koine/issues/2084) | ❌ [#2110](https://github.com/Atypical-Consulting/Koine/issues/2110) | ❌ [#2122](https://github.com/Atypical-Consulting/Koine/issues/2122) | ❌ [#2143](https://github.com/Atypical-Consulting/Koine/issues/2143) | ❌ [#2173](https://github.com/Atypical-Consulting/Koine/issues/2173) | ❌ [#2192](https://github.com/Atypical-Consulting/Koine/issues/2192) | ❌ [#2215](https://github.com/Atypical-Consulting/Koine/issues/2215) |
| [O06](#ev-o06) | Layer-first layout + arch test | 🟡 [#2087](https://github.com/Atypical-Consulting/Koine/issues/2087) | ❌ [#2111](https://github.com/Atypical-Consulting/Koine/issues/2111) | ❌ [#2124](https://github.com/Atypical-Consulting/Koine/issues/2124) | ❌ [#2144](https://github.com/Atypical-Consulting/Koine/issues/2144) | ❌ [#2174](https://github.com/Atypical-Consulting/Koine/issues/2174) | ❌ [#2193](https://github.com/Atypical-Consulting/Koine/issues/2193) | ❌ [#2216](https://github.com/Atypical-Consulting/Koine/issues/2216) |
| [O07](#ev-o07) | Reference-only emit & source maps | ✅ | ✅ | ❌ [#2125](https://github.com/Atypical-Consulting/Koine/issues/2125) | ❌ [#2145](https://github.com/Atypical-Consulting/Koine/issues/2145) | ❌ [#2175](https://github.com/Atypical-Consulting/Koine/issues/2175) | ❌ [#2194](https://github.com/Atypical-Consulting/Koine/issues/2194) | ❌ [#2217](https://github.com/Atypical-Consulting/Koine/issues/2217) |

## Quality

| ID | Feature | C# | TypeScript | Python | PHP | Rust | Java | Kotlin |
|---|---|:-:|:-:|:-:|:-:|:-:|:-:|:-:|
| [Q01](#ev-q01) | Snapshot coverage | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| [Q02](#ev-q02) | Real-toolchain conformance | ✅ | ✅ | ✅ | ✅ | ✅ | 🟡 [#2195](https://github.com/Atypical-Consulting/Koine/issues/2195) | 🟡 [#2218](https://github.com/Atypical-Consulting/Koine/issues/2218) |
| [Q03](#ev-q03) | Template coverage | ✅ | 🟡 [#2112](https://github.com/Atypical-Consulting/Koine/issues/2112) | 🟡 [#2126](https://github.com/Atypical-Consulting/Koine/issues/2126) | 🟡 [#2146](https://github.com/Atypical-Consulting/Koine/issues/2146) | 🟡 [#2176](https://github.com/Atypical-Consulting/Koine/issues/2176) | ✅ | 🟡 [#2219](https://github.com/Atypical-Consulting/Koine/issues/2219) |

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
- **TypeScript** 🟡 [#2100](https://github.com/Atypical-Consulting/Koine/issues/2100): `readonly T[]`/`ReadonlySet`/`ReadonlyMap` types, but the ctor assigns the caller's collection as-is (`Types.cs` WriteAssignment): no defensive copy.
- **Python** ✅: immutable `tuple`/`frozenset`/`Mapping` by type.
- **PHP** 🟡 [#2127](https://github.com/Atypical-Consulting/Koine/issues/2127): all collections lower to `array` (PhpTypeMapper.Map); a `Set` is never de-duplicated.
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
- **Java** 🟡 [#2177](https://github.com/Atypical-Consulting/Koine/issues/2177): `Pattern.compile(..).matcher().find()` (JavaExpressionTranslator): `regexMatchTimeoutMs` silently ignored, pattern recompiled per call; Java is absent from the invariants page's per-target ReDoS table.
- **Kotlin** 🟡 [#2196](https://github.com/Atypical-Consulting/Koine/issues/2196): `Regex(..).containsMatchIn` (KotlinExpressionTranslator): no timeout, Regex rebuilt per call; absent from the per-target ReDoS table.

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
- **Rust** 🟡 [#2148](https://github.com/Atypical-Consulting/Koine/issues/2148): `from_name`/`from_value`/`match_` exist (RustEmitter.Enums.cs) but no `ALL` list and no `name()`/`value()` accessors.
- **Java** ✅: Java `enum` with associated data; JavaEnumTests.
- **Kotlin** 🟡 [#2197](https://github.com/Atypical-Consulting/Koine/issues/2197): `enum class` with `entries`, `fromKey`/`tryFromKey` (KotlinEmitter.Enums.cs) but no `fromValue(Int)`.

<a id="ev-t07"></a>

**T07 · Quantity & `Range<T>`**

- **C#**: `CSharpEmitter.ValueObjects.cs :: WriteQuantityOperators; CSharpEmitter.Runtime.cs :: EmitRange`; proven by `R9ValueObjectTests.Quantity_mixed_unit_addition_is_prevented`.
- **TypeScript** ✅: WriteQuantityOps; runtime `Range` checks start<=end.
- **Python** ✅: unit-checked dunders; PyRuntime `Range`.
- **PHP** ✅: WriteQuantityOps; PhpRuntime `Range`.
- **Rust** 🟡 [#2149](https://github.com/Atypical-Consulting/Koine/issues/2149): unit-checked quantity ops OK, but `koine_runtime::Range::new` does not check `start <= end`.
- **Java** 🟡 [#2178](https://github.com/Atypical-Consulting/Koine/issues/2178): quantity `plus`/`minus` copy `this` unit without a unit-equality check; `Range` record has no `start <= end` guard (JavaRuntime.RangeSource).
- **Kotlin** 🟡 [#2198](https://github.com/Atypical-Consulting/Koine/issues/2198): unit-checked quantity ops OK, but runtime `Range<T>` has no `start <= end` check (KotlinRuntime).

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
- **TypeScript** 🟡 [#2101](https://github.com/Atypical-Consulting/Koine/issues/2101): nested types recursed, but no `AggregateRoot` marker for the root.
- **Python** ✅: PyRuntime `AggregateRoot` Protocol.
- **PHP** 🟡 [#2128](https://github.com/Atypical-Consulting/Koine/issues/2128): nested types recursed, but no `AggregateRoot` marker interface.
- **Rust** 🟡 [#2150](https://github.com/Atypical-Consulting/Koine/issues/2150): nested types recursed, but no `AggregateRoot` marker trait.
- **Java** 🟡 [#2179](https://github.com/Atypical-Consulting/Koine/issues/2179): nested types recursed, but no `AggregateRoot` marker interface.
- **Kotlin** 🟡 [#2199](https://github.com/Atypical-Consulting/Koine/issues/2199): nested types flattened, but no `AggregateRoot` marker interface.

<a id="ev-t12"></a>

**T12 · Optimistic concurrency (`versioned`)**

- **C#**: `CSharpEmitter.Entities.cs :: EmitEntity (isVersioned); CSharpEmitter.Runtime.cs :: EmitConcurrencyConflictException`; proven by `R11IdentityRepositoryTests.Versioned_aggregate_and_its_repository_compile`.
- **TypeScript** ❌ [#2102](https://github.com/Atypical-Consulting/Koine/issues/2102): `IsVersioned` never read in src/Koine.Emit.TypeScript: silently dropped.
- **Python** ✅: `version` + `ConcurrencyConflictError`; Versioned_aggregate_and_repository_typecheck_under_strict.
- **PHP** 🟡 [#2129](https://github.com/Atypical-Consulting/Koine/issues/2129): only a repository docblock; `ConcurrencyConflictException` exists in PhpRuntime but nothing uses it, no `version` on the root.
- **Rust** ❌ [#2151](https://github.com/Atypical-Consulting/Koine/issues/2151): `IsVersioned` never read: silently dropped.
- **Java** ❌ [#2180](https://github.com/Atypical-Consulting/Koine/issues/2180): `IsVersioned` never read: silently dropped (pizzeria and library use `versioned`).
- **Kotlin** ❌ [#2200](https://github.com/Atypical-Consulting/Koine/issues/2200): `IsVersioned` never read: silently dropped.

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
- **Java** 🟡 [#2181](https://github.com/Atypical-Consulting/Koine/issues/2181): `domainEvents()` snapshot exists but no `clearDomainEvents()`.
- **Kotlin** 🟡 [#2201](https://github.com/Atypical-Consulting/Koine/issues/2201): `domainEvents()` exists but no `clearDomainEvents()`.

<a id="ev-t15"></a>

**T15 · State machines (transition guards)**

- **C#**: `CSharpEmitter.cs :: BuildStateMachineConditions, WriteStateMachineGuard`; proven by `R7StateMachineTests.Illegal_transition_throws`.
- **TypeScript** ❌ [#2103](https://github.com/Atypical-Consulting/Koine/issues/2103): no `States` handling: a `->` transition assigns with no legal-source guard.
- **Python** ✅: BuildStateMachineConditions / WriteStateMachineGuard (C# port).
- **PHP** ❌ [#2130](https://github.com/Atypical-Consulting/Koine/issues/2130): no `States` handling: illegal transitions silently allowed.
- **Rust** ❌ [#2152](https://github.com/Atypical-Consulting/Koine/issues/2152): `EntityDecl.States` never read: illegal transitions silently allowed.
- **Java** ✅: JavaEmitter.Behaviors.cs WriteTransitionGuard; Java_state_machine_fixture snapshot.
- **Kotlin** 🟡 [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065): dropped on main; WriteTransitionGuard in PR #2065.

<a id="ev-t16"></a>

**T16 · Factories (factory-only construction)**

- **C#**: `CSharpEmitter.cs :: WriteFactory, WritePersistenceConstructor`; proven by `R8FactoryTests` (all-args ctor becomes private).
- **TypeScript** ✅: static factory + private ctor.
- **Python** ✅: `@classmethod` factory (Python has no private constructors).
- **PHP** 🟡 [#2131](https://github.com/Atypical-Consulting/Koine/issues/2131): factory OK, but `__construct` stays public, so the factory can be bypassed.
- **Rust** 🟡 [#2153](https://github.com/Atypical-Consulting/Koine/issues/2153): factory OK, but `pub fn new` stays public next to the factory.
- **Java** 🟡 [#2182](https://github.com/Atypical-Consulting/Koine/issues/2182): factory OK, but the entity constructor stays `public` (JavaEmitter.Entities.cs WriteEntityConstructor).
- **Kotlin** 🟡 [#2202](https://github.com/Atypical-Consulting/Koine/issues/2202): companion factory OK, but the primary constructor stays public.

<a id="ev-t17"></a>

**T17 · Specifications**

- **C#**: `CSharpEmitter.Behaviors.cs :: EmitSpecifications (+ spec-body inlining in CSharpExpressionTranslator)`; proven by `R10ServicesTests.Spec_call_as_a_let_body_compiles_and_runs`.
- **TypeScript** 🟡 [#2104](https://github.com/Atypical-Consulting/Koine/issues/2104): `is<Spec>` functions emitted (TypeScriptEmitter.Services.cs EmitSpecifications), but spec references are not inlined: no `specBodies` in the translator.
- **Python** ❌ [#2113](https://github.com/Atypical-Consulting/Koine/issues/2113): no spec handling; specs silently dropped.
- **PHP** 🟡 [#2132](https://github.com/Atypical-Consulting/Koine/issues/2132): `<Ctx>Specifications` emitted, but a spec call inside an expression renders `null /* unsupported call */`.
- **Rust** ❌ [#2154](https://github.com/Atypical-Consulting/Koine/issues/2154): `Specs` never read: silently dropped.
- **Java** ❌ [#2183](https://github.com/Atypical-Consulting/Koine/issues/2183): `ctx.Specs` never iterated: silently dropped.
- **Kotlin** ❌ [#2203](https://github.com/Atypical-Consulting/Koine/issues/2203): `ctx.Specs` never read: silently dropped (pizzeria `IsFreeOrder`).

<a id="ev-t18"></a>

**T18 · Domain services (pure + seam)**

- **C#**: `CSharpEmitter.Behaviors.cs :: EmitService`; proven by `R10ServicesTests.Seam_operation_emits_an_abstract_class`.
- **TypeScript** ✅: TypeScriptServicesSnapshotTests.
- **Python** 🟡 [#2114](https://github.com/Atypical-Consulting/Koine/issues/2114): bodied operations are emitted inside a `Protocol`, which cannot be instantiated.
- **PHP** ✅: PhpServicesTests.
- **Rust** ❌ [#2155](https://github.com/Atypical-Consulting/Koine/issues/2155): no `ServiceDecl` case; `ctx.Services` never read.
- **Java** ✅: interface with `default` bodies + abstract seams.
- **Kotlin** 🟡 [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065): dropped on main; EmitService in PR #2065.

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
- **Rust** 🟡 [#2156](https://github.com/Atypical-Consulting/Koine/issues/2156): `distinctBy` has no case and falls through to `/* unsupported call */ false`: compiles, always false.
- **Java** 🟡 [#2184](https://github.com/Atypical-Consulting/Koine/issues/2184): `distinctBy` has no case and falls through to `/* unsupported call */ false`: pizzeria's `lines.distinctBy(...)` invariant passes javac but always throws.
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
- **TypeScript** 🟡 [#2105](https://github.com/Atypical-Consulting/Koine/issues/2105): `///` becomes JSDoc, but `@deprecated` is dropped.
- **Python** 🟡 [#2115](https://github.com/Atypical-Consulting/Koine/issues/2115): docstrings, but `@deprecated` is dropped.
- **PHP** 🟡 [#2133](https://github.com/Atypical-Consulting/Koine/issues/2133): PHPDoc, but `@deprecated` is dropped.
- **Rust** 🟡 [#2157](https://github.com/Atypical-Consulting/Koine/issues/2157): `///` docs, but `Deprecated` is never read.
- **Java** 🟡 [#2185](https://github.com/Atypical-Consulting/Koine/issues/2185): Javadoc, but `Deprecated` is ignored.
- **Kotlin** 🟡 [#2204](https://github.com/Atypical-Consulting/Koine/issues/2204): KDoc, but `@deprecated` is dropped.

<a id="ev-a01"></a>

**A01 · Repository & Unit of Work contracts**

- **C#**: `CSharpEmitter.Aggregates.cs :: EmitRepository; CSharpEmitter.Cqrs.cs :: EmitUnitOfWork`; proven by `R11IdentityRepositoryTests`.
- **TypeScript** ✅: EmitRepository + UnitOfWork.cs; TypeScriptUnitOfWorkSnapshotTests.
- **Python** 🟡 [#2116](https://github.com/Atypical-Consulting/Koine/issues/2116): repository Protocol + finders OK; no domain-level per-context `UnitOfWork` contract (only the concrete one in infra).
- **PHP** 🟡 [#2134](https://github.com/Atypical-Consulting/Koine/issues/2134): repository + finders OK; no per-context unit of work.
- **Rust** 🟡 [#2158](https://github.com/Atypical-Consulting/Koine/issues/2158): repository trait + finders OK; no per-context unit of work.
- **Java** 🟡 [#2186](https://github.com/Atypical-Consulting/Koine/issues/2186): repository + finders OK; no domain-level `UnitOfWork` contract (only the infra class).
- **Kotlin** 🟡 [#2205](https://github.com/Atypical-Consulting/Koine/issues/2205): repository + finders OK; no per-context unit of work.

<a id="ev-a02"></a>

**A02 · Application services / use cases**

- **C#**: `CSharpEmitter.Cqrs.cs :: EmitApplicationService`; proven by `R12ApplicationTests`.
- **TypeScript** ✅: `Promise<T>` per use case.
- **Python** ✅: async Protocol.
- **PHP** ✅: sync interface (idiomatic for PHP).
- **Rust** ❌ [#2159](https://github.com/Atypical-Consulting/Koine/issues/2159): `ServiceDecl.UseCases` never emitted.
- **Java** ✅: `CompletableFuture` per use case.
- **Kotlin** 🟡 [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065): `suspend fun` use cases in PR #2065.

<a id="ev-a03"></a>

**A03 · Read models + projection**

- **C#**: `CSharpEmitter.Cqrs.cs :: EmitReadModel`; proven by `R12ApplicationTests.Read_model_projection_using_a_linq_aggregate_compiles`.
- **TypeScript** ✅: `<RM>Projection(src)`.
- **Python** ✅: `to_<rm>(src)`.
- **PHP** ✅: PhpCqrsTests.
- **Rust** ✅: `from_<source>`; Rust_read_models_and_queries snapshot.
- **Java** ✅: record + static `from(Src)`.
- **Kotlin** 🟡 [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065): EmitReadModel in PR #2065.

<a id="ev-a04"></a>

**A04 · Queries + handler seam**

- **C#**: `CSharpEmitter.Cqrs.cs :: EmitQuery, EmitQueryHandlerInterface`; proven by `R12ApplicationTests.Query_handler_runtime_type_is_emitted_once`.
- **TypeScript** 🟡 [#2106](https://github.com/Atypical-Consulting/Koine/issues/2106): query DTO interface only; no generic `QueryHandler<TQuery, TResult>` seam.
- **Python** ✅: PyRuntime `QueryHandler` Protocol.
- **PHP** ✅: runtime `QueryHandler` (emitted once).
- **Rust** 🟡 [#2160](https://github.com/Atypical-Consulting/Koine/issues/2160): query DTO struct only; no handler seam.
- **Java** ✅: JavaRuntime.QueryHandlerSource + EmitQueryHandler.
- **Kotlin** 🟡 [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065): EmitQuery/EmitQueryHandler in PR #2065.

<a id="ev-a05"></a>

**A05 · Policies**

- **C#**: `CSharpEmitter.Behaviors.cs :: EmitPolicy`; proven by `R10ServicesTests.Policy_emits_a_handler_seam`.
- **TypeScript** ✅: TypeScriptPoliciesSnapshotTests.
- **Python** ✅: Protocol seam.
- **PHP** ✅: PhpPoliciesTests.
- **Rust** ❌ [#2161](https://github.com/Atypical-Consulting/Koine/issues/2161): `ctx.Policies` never read.
- **Java** ✅: Java_policy_fixture snapshot.
- **Kotlin** 🟡 [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065): `fun interface` in PR #2065.

<a id="ev-a06"></a>

**A06 · Integration events (+ marker)**

- **C#**: `CSharpEmitter.cs :: EmitIntegrationEvent; CSharpEmitter.Runtime.cs :: EmitIntegrationEventInterface`; proven by `R14IntegrationEventsTests.Integration_event_emits_a_record_with_the_runtime_marker`.
- **TypeScript** ✅: readonly class; no marker needed under structural typing.
- **Python** 🟡 [#2117](https://github.com/Atypical-Consulting/Koine/issues/2117): emitted as a plain event; no `IntegrationEvent` marker base.
- **PHP** 🟡 [#2135](https://github.com/Atypical-Consulting/Koine/issues/2135): no `IntegrationEvent` marker interface.
- **Rust** 🟡 [#2162](https://github.com/Atypical-Consulting/Koine/issues/2162): no marker; integration events join the `DomainEvent` enum.
- **Java** 🟡 [#2187](https://github.com/Atypical-Consulting/Koine/issues/2187): records `implements DomainEvent`; no `IntegrationEvent` marker.
- **Kotlin** 🟡 [#2206](https://github.com/Atypical-Consulting/Koine/issues/2206): emitted as a `DomainEvent` subtype; no `IntegrationEvent` marker.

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
- **Python** ❌ [#2118](https://github.com/Atypical-Consulting/Koine/issues/2118): no `SubscribeDecl` handling (CrossEmitterSubscriberParityTests.Python_is_collision_safe_with_no_subscriber_seam).
- **PHP** ✅: PhpCrossContextTests.
- **Rust** ❌ [#2163](https://github.com/Atypical-Consulting/Koine/issues/2163): `ctx.Subscribes` never read.
- **Java** ✅: `Handle<Pub><Event>` on collision.
- **Kotlin** 🟡 [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065): EmitIntegrationEventHandler in PR #2065.

<a id="ev-a09"></a>

**A09 · Concrete application layer (`--layers application`)**

- **C#**: `CSharpEmitter.Application.cs :: EmitApplicationLayer, EmitCommandHandler, EmitFactoryHandler, EmitQueryHandler, EmitValidator, EmitDiExtension, WriteDispatchEvents`; proven by `R18CSharpApplicationTests.Application_layer_output_roslyn_compiles`.
- **TypeScript** ❌ [#2107](https://github.com/Atypical-Consulting/Koine/issues/2107): `TsLayer` is {Domain, Infrastructure}; `application` accepted and ignored by ParseLayers.
- **Python** ❌ [#2119](https://github.com/Atypical-Consulting/Koine/issues/2119): `PythonLayer` is {Domain, Infrastructure}; `application` silently ignored.
- **PHP** ❌ [#2136](https://github.com/Atypical-Consulting/Koine/issues/2136): no layers at all; `--layers` ignored.
- **Rust** ❌ [#2164](https://github.com/Atypical-Consulting/Koine/issues/2164): no layers; `--layers` ignored.
- **Java** ❌ [#2188](https://github.com/Atypical-Consulting/Koine/issues/2188): `JavaLayer` is {Domain, Infrastructure}; `application` accepted and ignored.
- **Kotlin** ❌ [#2207](https://github.com/Atypical-Consulting/Koine/issues/2207): no layers; `--layers` ignored.

<a id="ev-s01"></a>

**S01 · Multi-context, `module`s & cross-context refs**

- **C#**: `CSharpEmitter.cs :: Emit (ModelIndex.NamespaceOf(ctx, ModulePath)), FolderFor; UsingCollector.cs`; proven by `R13ModulesImportsTests`.
- **TypeScript** ✅: folder per context/module; relative imports.
- **Python** ✅: module sub-packages.
- **PHP** 🟡 [#2137](https://github.com/Atypical-Consulting/Koine/issues/2137): namespace per context OK; `module` ignored, module types land in the context namespace.
- **Rust** 🟡 [#2165](https://github.com/Atypical-Consulting/Koine/issues/2165): module per context OK; `module` flattened (`ModulePath` never read).
- **Java** 🟡 [#2189](https://github.com/Atypical-Consulting/Koine/issues/2189): package per context OK; `module` flattened into the context package.
- **Kotlin** 🟡 [#2208](https://github.com/Atypical-Consulting/Koine/issues/2208): package per context OK; `module` flattened into the context package.

<a id="ev-s02"></a>

**S02 · Namespace / package remap**

- **C#**: `CSharpEmitter.cs :: RemapNamespaces`; proven by `R16NamespaceMapTests`.
- **TypeScript** ✅: TsEmitterOptionsTests.
- **Python** ✅: PythonPackageMapTests.
- **PHP** ✅: PhpEmitterOptions.RemapNamespace.
- **Rust** 🟡 [#2166](https://github.com/Atypical-Consulting/Koine/issues/2166): RustEmitterOptions.RemapModule is wired but has no test.
- **Java** ✅: JavaEmitterOptions.PackageMap.
- **Kotlin** 🟡 [#2209](https://github.com/Atypical-Consulting/Koine/issues/2209): PackageMap is wired but has no test.

<a id="ev-s03"></a>

**S03 · Shared kernel (dedicated kernel namespace)**

- **C#**: `CSharpEmitter.cs :: Emit (index.IsSharedKernelType / KernelNamespaceOfType branch)`; proven by `R14SharedKernelAclTests.A_shared_enum_emits_into_the_kernel_namespace_and_compiles`.
- **TypeScript** 🟡 [#2108](https://github.com/Atypical-Consulting/Koine/issues/2108): shared type emitted once in its owner context; no dedicated kernel module.
- **Python** 🟡 [#2120](https://github.com/Atypical-Consulting/Koine/issues/2120): shared type stays in its owner package; no `shared_kernel` package.
- **PHP** 🟡 [#2138](https://github.com/Atypical-Consulting/Koine/issues/2138): shared type stays in its owner namespace; no kernel namespace.
- **Rust** 🟡 [#2167](https://github.com/Atypical-Consulting/Koine/issues/2167): shared type homed in its owner module (RustTypeMapper.ResolveOwnerContext); no kernel module.
- **Java** 🟡 [#2190](https://github.com/Atypical-Consulting/Koine/issues/2190): shared type emitted once into its owner package; no kernel package.
- **Kotlin** 🟡 [#2210](https://github.com/Atypical-Consulting/Koine/issues/2210): shared type stays in its declaring package; no kernel package.

<a id="ev-s04"></a>

**S04 · ACL translators**

- **C#**: `CSharpEmitter.cs :: EmitAclTranslator`; proven by `R14SharedKernelAclTests.An_acl_relation_emits_a_translator_interface_in_the_downstream_context`.
- **TypeScript** ✅: TypeScriptAclSnapshotTests.
- **Python** ✅: PythonEmitter.Acl.cs.
- **PHP** ✅: PhpContextMapTests.Acl_translator_snapshot.
- **Rust** ❌ [#2168](https://github.com/Atypical-Consulting/Koine/issues/2168): no ACL handling in src/Koine.Emit.Rust.
- **Java** ✅: Java_acl_fixture snapshot.
- **Kotlin** 🟡 [#2065](https://github.com/Atypical-Consulting/Koine/pull/2065): EmitAclTranslators in PR #2065.

<a id="ev-o01"></a>

**O01 · Infrastructure: repositories + unit of work**

- **C#**: `CSharpEmitter.Infrastructure.cs :: EmitInfrastructure, EmitDbContext; CSharpEmitter.Infrastructure.Repositories.cs :: EmitRepositoryImpl, WriteFinderImpl, EmitUnitOfWorkImpl`; proven by `R18CSharpInfrastructureTests.Round_trip_harness_persists_and_reloads_a_simple_aggregate` (EF Core).
- **TypeScript** ✅: in-memory `AggregateStore` behind an injectable seam (dependency-light by design, #241).
- **Python** ✅: in-memory store behind an injectable seam (by design, #241).
- **PHP** ❌ [#2139](https://github.com/Atypical-Consulting/Koine/issues/2139): no infrastructure layer.
- **Rust** ❌ [#2169](https://github.com/Atypical-Consulting/Koine/issues/2169): no infrastructure layer.
- **Java** ✅: in-memory repos + UnitOfWork (by design, #1090/#1726).
- **Kotlin** ❌ [#2211](https://github.com/Atypical-Consulting/Koine/issues/2211): no infrastructure layer.

<a id="ev-o02"></a>

**O02 · Infrastructure: transactional outbox**

- **C#**: `CSharpEmitter.Infrastructure.Outbox.cs :: EmitOutboxMessage, EmitIntegrationEventDispatcher`; proven by `R18CSharpInfrastructureTests.Publishing_context_emits_outbox_and_dispatcher`.
- **TypeScript** ✅: Infrastructure.Outbox.cs.
- **Python** ✅: Infrastructure.Outbox.cs.
- **PHP** ❌ [#2140](https://github.com/Atypical-Consulting/Koine/issues/2140): none.
- **Rust** ❌ [#2170](https://github.com/Atypical-Consulting/Koine/issues/2170): none.
- **Java** ✅: outbox + IntegrationEventDispatcher.
- **Kotlin** ❌ [#2212](https://github.com/Atypical-Consulting/Koine/issues/2212): none.

<a id="ev-o03"></a>

**O03 · Infrastructure: pipeline behaviors + composition root**

- **C#**: `CSharpEmitter.Application.cs :: EmitValidationBehavior, EmitTransactionBehavior; CSharpEmitter.Infrastructure.cs :: EmitServiceCollectionExtension`; proven by `R18CSharpInfrastructureTests.Di_extension_registers_dbcontext_repositories_uow_and_dispatcher`.
- **TypeScript** ✅: Infrastructure.Behaviors.cs + composition root.
- **Python** ✅: behaviors + provider.
- **PHP** ❌ [#2141](https://github.com/Atypical-Consulting/Koine/issues/2141): none.
- **Rust** ❌ [#2171](https://github.com/Atypical-Consulting/Koine/issues/2171): none.
- **Java** ✅: Infrastructure.Behaviors.cs + `<Ctx>Infrastructure.create()`.
- **Kotlin** ❌ [#2213](https://github.com/Atypical-Consulting/Koine/issues/2213): none.

<a id="ev-o04"></a>

**O04 · API layer (`--layers api`, `@route`/`@auth`)**

- **C#**: `CSharpEmitter.Api.cs :: EmitApiLayer, WriteCommandEndpoint, WriteFactoryEndpoint, WriteQueryEndpoint (routes from Koine.Emit.Common/RouteDerivation.cs)`; proven by `R18CSharpApplicationTests.Api_layer_annotated_output_compiles`.
- **TypeScript** ❌ [#2109](https://github.com/Atypical-Consulting/Koine/issues/2109): `api` dropped by ParseLayers.
- **Python** ❌ [#2121](https://github.com/Atypical-Consulting/Koine/issues/2121): `api` silently ignored.
- **PHP** ❌ [#2142](https://github.com/Atypical-Consulting/Koine/issues/2142): none.
- **Rust** ❌ [#2172](https://github.com/Atypical-Consulting/Koine/issues/2172): none; route annotations ignored.
- **Java** ❌ [#2191](https://github.com/Atypical-Consulting/Koine/issues/2191): `api` dropped by ParseLayers.
- **Kotlin** ❌ [#2214](https://github.com/Atypical-Consulting/Koine/issues/2214): none.

<a id="ev-o05"></a>

**O05 · Realtime layer (`--layers realtime`)**

- **C#**: `CSharpEmitter.Realtime.cs :: EmitRealtimeLayer`; proven by `R18CSharpRealtimeTests.Realtime_layer_output_compiles` (shipped; follow-ups in #2084).
- **TypeScript** ❌ [#2110](https://github.com/Atypical-Consulting/Koine/issues/2110): `realtime` silently dropped.
- **Python** ❌ [#2122](https://github.com/Atypical-Consulting/Koine/issues/2122): `realtime` silently dropped.
- **PHP** ❌ [#2143](https://github.com/Atypical-Consulting/Koine/issues/2143): none.
- **Rust** ❌ [#2173](https://github.com/Atypical-Consulting/Koine/issues/2173): none.
- **Java** ❌ [#2192](https://github.com/Atypical-Consulting/Koine/issues/2192): `realtime` silently dropped.
- **Kotlin** ❌ [#2215](https://github.com/Atypical-Consulting/Koine/issues/2215): none.

<a id="ev-o06"></a>

**O06 · Layer-first layout + arch test**

- **C#**: `CSharpEmitter.cs :: LayerNs, KindForFolder; CSharpEmitter.ArchTest.cs :: EmitArchTest`; proven by `R18CSharpLayoutTests.Arch_test_fails_when_a_domain_type_references_an_outer_layer` (shipped; follow-ups in #2087).
- **TypeScript** ❌ [#2111](https://github.com/Atypical-Consulting/Koine/issues/2111): Layout/EmitArchTest never read; fixed kind-folder layout.
- **Python** ❌ [#2124](https://github.com/Atypical-Consulting/Koine/issues/2124): kind-folder layout only.
- **PHP** ❌ [#2144](https://github.com/Atypical-Consulting/Koine/issues/2144): fixed kind-folder layout.
- **Rust** ❌ [#2174](https://github.com/Atypical-Consulting/Koine/issues/2174): single flat crate layout.
- **Java** ❌ [#2193](https://github.com/Atypical-Consulting/Koine/issues/2193): Layout/EmitArchTest never read.
- **Kotlin** ❌ [#2216](https://github.com/Atypical-Consulting/Koine/issues/2216): single per-context package layout.

<a id="ev-o07"></a>

**O07 · Reference-only emit & source maps**

- **C#**: `CSharpEmitter.cs :: RefOnly, WriteRefStubBlockBody; Assemble (#line source maps)`; proven by `ReferenceOnlyEmitTests.CSharp_referenceOnly_output_roslyn_compiles; CliBuildSourceMapsTests`.
- **TypeScript** ✅: RefOnly stubs + SourceMapV3; TypeScriptRefOnlyTests.
- **Python** ❌ [#2125](https://github.com/Atypical-Consulting/Koine/issues/2125): ReferenceOnly / SourceMaps ignored.
- **PHP** ❌ [#2145](https://github.com/Atypical-Consulting/Koine/issues/2145): PhpEmitterProvider maps neither option.
- **Rust** ❌ [#2175](https://github.com/Atypical-Consulting/Koine/issues/2175): neither option consumed.
- **Java** ❌ [#2194](https://github.com/Atypical-Consulting/Koine/issues/2194): neither option consumed.
- **Kotlin** ❌ [#2217](https://github.com/Atypical-Consulting/Koine/issues/2217): neither option consumed.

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
- **Java** 🟡 [#2195](https://github.com/Atypical-Consulting/Koine/issues/2195): `javac` only: emitted code is never executed (the T20 `distinctBy` bug passes).
- **Kotlin** 🟡 [#2218](https://github.com/Atypical-Consulting/Koine/issues/2218): `kotlinc` only: emitted code is never executed.

<a id="ev-q03"></a>

**Q03 · Template coverage**

- **C#**: TemplatesValidationTests.Template_emits_csharp_that_compiles (theory over every template) (every template, Roslyn).
- **TypeScript** 🟡 [#2112](https://github.com/Atypical-Consulting/Koine/issues/2112): only `starters/ordering` goes through tsc + node (DemoBuildTests).
- **Python** 🟡 [#2126](https://github.com/Atypical-Consulting/Koine/issues/2126): only `starters/ordering` goes through mypy (DemoBuildTests).
- **PHP** 🟡 [#2146](https://github.com/Atypical-Consulting/Koine/issues/2146): only `starters/ordering` is phpstan-checked; pizzeria checked for layout only.
- **Rust** 🟡 [#2176](https://github.com/Atypical-Consulting/Koine/issues/2176): all but `ticketing` are cargo-checked.
- **Java** ✅: JavaConformanceTests.Template_emits_java_that_compiles over every template.
- **Kotlin** 🟡 [#2219](https://github.com/Atypical-Consulting/Koine/issues/2219): only `billing` and `pizzeria` go through kotlinc.

## Keeping this page honest

When a PR closes one of the linked issues, it flips the cell to ✅, updates the evidence note and the counts above, and ticks the item in the epic. A new construct or layer added to C# gets a new row here with a ❌ (and an issue) for every target that does not emit it yet.

## See also

- [Feature catalogue](/Koine/guides/feature-catalogue/): every construct, its `.koi` syntax and the C# it emits.
- [CLI reference](/Koine/guides/cli/): `--target`, `--layers` and the per-target infrastructure layers.
- [Invariants: bounded evaluation](/Koine/reference/invariants/#bounded-evaluation-redos-hardening): how each target honours the regex match budget.
