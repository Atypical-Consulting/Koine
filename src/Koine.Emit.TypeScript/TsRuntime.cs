namespace Koine.Compiler;

/// <summary>
/// The once-emitted TypeScript runtime support, the analogue of the C# emitter's
/// <c>Koine.Runtime</c> files. It is written to a single <c>runtime.ts</c> at the output
/// root and exports the shared domain primitives every generated module imports:
/// <list type="bullet">
/// <item><c>Decimal</c> — a string-backed exact decimal (money fidelity; a JS
/// <c>number</c> is lossy).</item>
/// <item><c>Instant</c> — a branded ISO-8601 string with <c>Instant.now()</c>.</item>
/// <item><c>DomainInvariantViolationError</c> — thrown when an invariant/illegal transition fails.</item>
/// <item><c>ValueObject</c> — a structural-equality helper (the <c>equals</c> contract).</item>
/// <item><c>Range&lt;T&gt;</c> — a closed interval with containment/overlap.</item>
/// </list>
/// The contents are a fixed string constant (no per-model state), so emission is
/// deterministic and byte-identical across runs.
/// </summary>
internal static class TsRuntime
{
    /// <summary>The relative path of the emitted runtime module (no extension, for imports).</summary>
    public const string ModuleName = "runtime";

    /// <summary>The emitted runtime file path.</summary>
    public const string FileName = "runtime.ts";

    /// <summary>
    /// The shared infrastructure-runtime module (no extension, for imports), emitted once at the output
    /// root only when the opt-in Infrastructure layer is requested (issue #241). It exports the
    /// dependency-light persistence seam (<c>AggregateStore</c> + an in-memory default), the transactional
    /// outbox primitives, and the command-pipeline behavior types every generated infrastructure file
    /// shares — the TS analogue of the C# runtime's infrastructure support.
    /// </summary>
    public const string InfrastructureModuleName = "infrastructure-runtime";

    /// <summary>The emitted infrastructure-runtime file path (off by default; Infrastructure layer only).</summary>
    public const string InfrastructureFileName = "infrastructure-runtime.ts";

    /// <summary>
    /// The runtime module source for a given neutral <see cref="Koine.Compiler.Emit.EmitterOptions.RegexMatchTimeoutMs"/>
    /// intent. When the key is unset (the default) this is <see cref="Source"/> verbatim — byte-identical
    /// to the historical emitter. When set, the <c>regexMatch</c> seam gains an advisory
    /// <c>timeoutMs?: number</c> parameter (and a doc note that stock <c>RegExp</c> ignores it) so the
    /// documented RE2/linear-engine swap point can honor the author's bound (#794/#812). The default
    /// engine's match behavior is unchanged either way.
    /// </summary>
    public static string SourceFor(int? regexMatchTimeoutMs) =>
        regexMatchTimeoutMs is null
            ? Source
            : Source.Replace(DefaultRegexMatchSeam, AdvisoryRegexMatchSeam, StringComparison.Ordinal);

    /// <summary>
    /// The historical <c>regexMatch</c> seam (doc tail + signature), as it appears verbatim in
    /// <see cref="Source"/>. <see cref="SourceFor"/> swaps it for <see cref="AdvisoryRegexMatchSeam"/>
    /// only when a match-timeout budget is configured.
    /// </summary>
    private const string DefaultRegexMatchSeam =
        """
         * untrusted input, and every generated `matches` invariant picks it up. (Koine #641.)
         */
        export function regexMatch(pattern: RegExp, input: string): boolean {
        """;

    /// <summary>
    /// The <c>regexMatch</c> seam carrying the advisory <c>timeoutMs?</c> parameter (#794/#812): the
    /// signature gains the budget the author set and the doc states it is advisory until a linear-time
    /// engine honoring it is wired in. The body is unchanged, so default-engine matching is identical.
    /// </summary>
    private const string AdvisoryRegexMatchSeam =
        """
         * untrusted input, and every generated `matches` invariant picks it up. (Koine #641.)
         *
         * `timeoutMs` carries the author's `regexMatchTimeoutMs` budget (#794/#812) to that swap point.
         * It is ADVISORY: stock `RegExp` ignores it, so matching is unchanged until a linear-time engine
         * that honors the bound is wired in here.
         */
        export function regexMatch(pattern: RegExp, input: string, timeoutMs?: number): boolean {
        """;

    /// <summary>
    /// The <c>AggregateRoot</c> marker, appended to the runtime only when the model declares an aggregate
    /// (so a model without one stays byte-identical, #2101). The TS analogue of C#'s <c>IAggregateRoot</c>,
    /// but typed by the root's identity.
    /// </summary>
    public const string AggregateRootSource =
        """

        /** Marks an entity as the consistency boundary (root) of an aggregate. */
        export interface AggregateRoot<TId> {
          readonly id: TId;
        }
        """;

    /// <summary>
    /// The generic <c>QueryHandler</c> seam, appended to the runtime only when the model declares a query
    /// (a model without one stays byte-identical, #2106). The TS analogue of C#'s <c>IQueryHandler</c>.
    /// </summary>
    public const string QueryHandlerSource =
        """

        /** The seam every query handler implements: answer one query with its result. */
        export interface QueryHandler<TQuery, TResult> {
          handle(query: TQuery): Promise<TResult>;
        }
        """;

    /// <summary>
    /// The application-layer seams (#2107), appended to the runtime only when <c>--layers application</c>
    /// is set and an aggregate can be orchestrated, so every other model stays byte-identical. The TS
    /// analogues of C#'s <c>IDomainEventDispatcher</c> and the handlers' not-found exception.
    /// </summary>
    public const string ApplicationSource =
        """

        /**
         * Delivers a committed domain event in-process (the C# `IDomainEventDispatcher`). The generated
         * application handlers dispatch each recorded event after the unit of work commits. Koine emits
         * the contract, not an implementation: supply your own (or the realtime layer's broadcaster).
         */
        export interface DomainEventDispatcher {
          dispatch(domainEvent: DomainEvent): Promise<void>;
        }

        /** The string key of an identity: a strongly-typed id's `value`, or the id itself. */
        export function idKey(id: unknown): string {
          if (id !== null && typeof id === 'object' && 'value' in id) {
            return String((id as { value: unknown }).value);
          }
          return String(id);
        }

        /** Thrown by a generated application handler when the aggregate it loads does not exist. */
        export class AggregateNotFoundError extends Error {
          readonly typeName: string;
          readonly id: unknown;

          constructor(typeName: string, id: unknown) {
            super(`${typeName} '${idKey(id)}' was not found.`);
            this.name = 'AggregateNotFoundError';
            this.typeName = typeName;
            this.id = id;
          }
        }
        """;

    /// <summary>
    /// The realtime transport seam (#2110), appended only when <c>--layers realtime</c> emits a broadcaster.
    /// The TS analogue of SignalR's hub context, kept framework-free.
    /// </summary>
    public const string RealtimeSource =
        """

        /**
         * The realtime transport seam the generated hub and broadcaster write to. Adapt it to your
         * server: with socket.io, `send` is `io.to(group).emit(event, payload)` and `join`/`leave` are
         * `socket.join(group)`/`socket.leave(group)` for the connection's socket.
         */
        export interface RealtimeTransport {
          send(group: string, event: string, payload: unknown): Promise<void>;
          join(connectionId: string, group: string): Promise<void>;
          leave(connectionId: string, group: string): Promise<void>;
        }
        """;

    /// <summary>
    /// The API-layer seam (#2109), appended only when <c>--layers api</c> emits a route table: the
    /// framework-free route/request/response shapes, the request decoders the generated routes build their
    /// application requests with, and a reference dispatcher. The TS analogue of ASP.NET Minimal APIs'
    /// routing + model binding, kept to plain functions so any HTTP framework can sit in front of it.
    /// </summary>
    public const string ApiSource =
        """

        export type ApiMethod = 'GET' | 'POST' | 'PUT' | 'DELETE' | 'PATCH';

        /** The route values a request matched, keyed by the `{token}` names of its path template. */
        export type ApiParams = Readonly<Record<string, string>>;

        /** What a generated route handles: matched route values, the query string and the parsed JSON body. */
        export interface ApiRequest {
          readonly params: ApiParams;
          readonly query: Readonly<Record<string, unknown>>;
          readonly body?: unknown;
        }

        /** What a generated route answers: an HTTP status and an optional body to serialize. */
        export interface ApiResponse {
          readonly status: number;
          readonly body?: unknown;
        }

        /**
         * One generated HTTP operation. `path` is the OpenAPI-style template (`/orders/{id}`); `auth` is the
         * role an `@auth` annotation requires. Mount a route table through `dispatchApi`, or adapt each route
         * onto your framework (Express/Hono: `app[method.toLowerCase()](path.replace(/\{(\w+)[^}]*\}/g, ':$1'), ...)`).
         */
        export interface ApiRoute {
          readonly method: ApiMethod;
          readonly path: string;
          readonly auth?: string;
          handle(request: ApiRequest): Promise<ApiResponse>;
        }

        /** A request rejected before it reaches a handler (undecodable or invalid input): HTTP 400. */
        export class ApiBadRequestError extends Error {
          readonly errors: readonly string[];

          constructor(errors: readonly string[]) {
            super(errors.join('; '));
            this.name = 'ApiBadRequestError';
            this.errors = errors;
          }
        }

        /** Decodes one JSON/route/query value into its domain type; `path` names it in a 400's message. */
        export type ApiDecoder<T> = (value: unknown, path: string) => T;

        function apiReject(path: string, expected: string): never {
          throw new ApiBadRequestError([`${path}: expected ${expected}`]);
        }

        export function decodeObject(value: unknown, path: string): Readonly<Record<string, unknown>> {
          if (value === null || typeof value !== 'object' || Array.isArray(value)) {
            apiReject(path, 'an object');
          }
          return value as Record<string, unknown>;
        }

        export function decodeString(value: unknown, path: string): string {
          return typeof value === 'string' ? value : apiReject(path, 'a string');
        }

        /** An integer: a JSON number, or the digit string a route or query value carries. */
        export function decodeInt(value: unknown, path: string): number {
          const n = typeof value === 'string' && /^[+-]?\d+$/.test(value.trim()) ? Number(value) : value;
          return typeof n === 'number' && Number.isSafeInteger(n) ? n : apiReject(path, 'an integer');
        }

        export function decodeBool(value: unknown, path: string): boolean {
          if (typeof value === 'boolean') {
            return value;
          }
          return value === 'true' ? true : value === 'false' ? false : apiReject(path, 'a boolean');
        }

        /** A decimal: a decimal string (exact) or a JSON number. */
        export function decodeDecimal(value: unknown, path: string): Decimal {
          if (typeof value === 'number' && Number.isFinite(value)) {
            return new Decimal(String(value));
          }
          return typeof value === 'string' ? new Decimal(value) : apiReject(path, 'a decimal');
        }

        /** An instant, normalized to the ISO-8601 UTC form the runtime compares as a string. */
        export function decodeInstant(value: unknown, path: string): Instant {
          return typeof value === 'string' && !Number.isNaN(Date.parse(value))
            ? Instant.of(new Date(value).toISOString())
            : apiReject(path, 'an ISO-8601 instant');
        }

        export function decodeOptional<T>(inner: ApiDecoder<T>): ApiDecoder<T | undefined> {
          return (value, path) => (value === undefined || value === null ? undefined : inner(value, path));
        }

        /** A list: a JSON array, or a lone query-string value (`?ids=a` binds as `['a']`). */
        export function decodeList<T>(inner: ApiDecoder<T>): ApiDecoder<readonly T[]> {
          return (value, path) => {
            const items = Array.isArray(value) ? value : typeof value === 'string' ? [value] : apiReject(path, 'an array');
            return items.map((e, i) => inner(e, `${path}[${i}]`));
          };
        }

        export function decodeSet<T>(inner: ApiDecoder<T>): ApiDecoder<ReadonlySet<T>> {
          return (value, path) => new Set(decodeList(inner)(value, path));
        }

        /** A type the generated decoders cannot read from a request (a map, a range, an entity): bind it by hand. */
        export function decodeUnsupported(): ApiDecoder<never> {
          return (_value, path) => {
            throw new Error(`${path}: this type cannot be decoded from a request; bind it by hand.`);
          };
        }

        /** Builds a route's application request, then runs its validator: a failed rule is an ApiBadRequestError (400). */
        export function apiInput<T>(build: () => T, validate?: (input: T) => readonly string[]): T {
          const input = build();
          const errors = validate === undefined ? [] : validate(input);
          if (errors.length > 0) {
            throw new ApiBadRequestError(errors);
          }
          return input;
        }

        function apiSegment(raw: string): string {
          try {
            return decodeURIComponent(raw);
          } catch {
            return raw;
          }
        }

        /**
         * Matches a request path against a route template, returning its route values or undefined. Literal
         * segments compare case-insensitively (as ASP.NET routing does); `{name}` captures one segment,
         * `{name?}` an optional trailing one and `{*name}` the rest of the path. A constraint (`{id:guid}`) is
         * not enforced, and a segment mixing literal text and a token (`{name}.{ext}`) is not supported.
         */
        export function matchApiPath(template: string, path: string): ApiParams | undefined {
          const want = template.split('/').filter((s) => s.length > 0);
          const got = path.split('?')[0].split('/').filter((s) => s.length > 0);
          const params: Record<string, string> = {};
          for (let i = 0; i < want.length; i++) {
            const token = /^\{(\*{0,2})([^{}]*)\}$/.exec(want[i]);
            // The bare name, as the compiler's RouteTemplate.ParameterName reads it: up to `:`, minus a trailing `?`.
            const name = token === null ? '' : token[2].split(':')[0].replace(/\?$/, '');
            if (token !== null && token[1].length > 0) {
              params[name] = got.slice(i).map(apiSegment).join('/');
              return params;
            }
            if (i >= got.length) {
              return token !== null && token[2].endsWith('?') ? params : undefined;
            }
            if (token !== null) {
              params[name] = apiSegment(got[i]);
            } else if (want[i].toLowerCase() !== got[i].toLowerCase()) {
              return undefined;
            }
          }
          return got.length === want.length ? params : undefined;
        }

        /** Lower is more specific: a literal segment beats a token, which beats a catch-all (ASP.NET's precedence). */
        function apiRouteRank(template: string): number {
          return template.split('/').reduce((rank, s) => rank + (s.startsWith('{*') ? 1000 : s.startsWith('{') ? 1 : 0), 0);
        }

        /** An incoming HTTP call, as a framework adapter hands it to dispatchApi. */
        export interface ApiCall {
          readonly method: string;
          readonly path: string;
          readonly query?: Readonly<Record<string, unknown>>;
          readonly body?: unknown;
          /** The authenticated caller's roles; undefined when the call is anonymous. */
          readonly roles?: readonly string[];
        }

        /**
         * A reference dispatcher over a generated route table: picks the most specific matching route,
         * enforces its `auth` role (401 anonymous, 403 without the role; C# reads the same string as a
         * policy name), runs it, and maps ApiBadRequestError and a violated invariant or precondition to 400
         * (as the OpenAPI document describes) and AggregateNotFoundError to 404. No matching route is a 404;
         * any other error propagates (your framework's 500).
         */
        export async function dispatchApi(routes: readonly ApiRoute[], call: ApiCall): Promise<ApiResponse> {
          const method = call.method.toUpperCase();
          let best: { route: ApiRoute; params: ApiParams } | undefined;
          for (const route of routes) {
            const params = route.method === method ? matchApiPath(route.path, call.path) : undefined;
            if (params !== undefined && (best === undefined || apiRouteRank(route.path) < apiRouteRank(best.route.path))) {
              best = { route, params };
            }
          }
          if (best === undefined) {
            return { status: 404 };
          }
          const { route, params } = best;
          if (route.auth !== undefined && call.roles === undefined) {
            return { status: 401 };
          }
          if (route.auth !== undefined && !call.roles!.includes(route.auth)) {
            return { status: 403 };
          }
          try {
            return await route.handle({ params, query: call.query ?? {}, body: call.body });
          } catch (e) {
            if (e instanceof ApiBadRequestError) {
              return { status: 400, body: { errors: e.errors } };
            }
            if (e instanceof DomainInvariantViolationError) {
              return { status: 400, body: { errors: [e.rule] } };
            }
            if (e instanceof AggregateNotFoundError) {
              return { status: 404, body: { error: e.message } };
            }
            throw e;
          }
        }
        """;

    /// <summary>The full source of the runtime module.</summary>
    public const string Source =
        """
        // <auto-generated/>
        // Koine TypeScript runtime: shared domain primitives, emitted once.

        /** Thrown when a domain invariant or illegal state transition is violated. */
        export class DomainInvariantViolationError extends Error {
          readonly typeName: string;
          readonly rule: string;

          constructor(type: string, rule: string) {
            super(`Invariant violated on ${type}: ${rule}`);
            this.name = 'DomainInvariantViolationError';
            this.typeName = type;
            this.rule = rule;
          }
        }

        /**
         * Evaluates a `matches`-invariant regex. Every generated `matches` guard routes through this
         * one helper so an author-supplied pattern over untrusted input has a single hardening seam.
         *
         * JavaScript has NO synchronous per-call regex timeout (unlike .NET's `Regex` matchTimeout),
         * so a catastrophic-backtracking pattern can still block the event loop on adversarial input —
         * a ReDoS risk at the value object's trust boundary that the host language cannot bound without
         * changing match semantics. This helper therefore PRESERVES `matches` semantics exactly (it is
         * `pattern.test(input)`, identical to every other Koine target) and instead exists as the ONE
         * place to harden: drop in a linear-time engine (e.g. RE2) here to bound execution for
         * untrusted input, and every generated `matches` invariant picks it up. (Koine #641.)
         */
        export function regexMatch(pattern: RegExp, input: string): boolean {
          return pattern.test(input);
        }

        /**
         * The marker every domain event satisfies: a record of something that happened,
         * stamped with the instant it occurred. An aggregate records these as it mutates
         * (its `domainEvents` collection) — the analogue of the C# `IDomainEvent`.
         */
        export interface DomainEvent {
          readonly occurredOn: Instant;
        }

        /**
         * An exact, string-backed decimal for money fidelity (a JS `number` is lossy).
         * The value is normalized to a canonical string so structural equality is reliable.
         *
         * Construction is string-only on purpose: a JS `number` literal such as `1e-7` or
         * `1e21` would already have lost precision (or be in exponential form) before it
         * reached this constructor. Callers pass the exact textual form. Exponential
         * notation IS accepted in the string (`'1e-7'`, `'1.5E3'`) and normalized to a
         * fixed-point decimal string with no float round-trip.
         */
        export class Decimal {
          readonly value: string;

          constructor(value: string) {
            const normalized = Decimal.normalize(value);
            if (normalized === undefined) {
              throw new DomainInvariantViolationError('Decimal', `not a valid decimal: '${value}'`);
            }
            this.value = normalized;
          }

          /** Builds a Decimal from a plain integer (safe: integers below 2^53 are exact in JS). */
          static fromInt(value: number): Decimal {
            if (!Number.isInteger(value)) {
              throw new DomainInvariantViolationError('Decimal', `not an integer: '${value}'`);
            }
            return new Decimal(value.toString());
          }

          private static normalize(raw: string): string | undefined {
            const trimmed = raw.trim();
            // Accept plain decimals and exponential notation; reject anything else.
            if (!/^[+-]?(\d+(\.\d+)?|\.\d+)([eE][+-]?\d+)?$/.test(trimmed)) {
              return undefined;
            }
            const fixed = Decimal.expandExponential(trimmed);
            const negative = fixed.startsWith('-');
            const digits = fixed.replace(/^[+-]/, '');
            const dot = digits.indexOf('.');
            let intPart = dot < 0 ? digits : digits.slice(0, dot);
            let fracPart = dot < 0 ? '' : digits.slice(dot + 1);
            intPart = intPart.replace(/^0+(?=\d)/, '');
            if (intPart === '') {
              intPart = '0';
            }
            fracPart = fracPart.replace(/0+$/, '');
            const sign = negative && (intPart !== '0' || fracPart !== '') ? '-' : '';
            return fracPart.length > 0 ? `${sign}${intPart}.${fracPart}` : `${sign}${intPart}`;
          }

          /**
           * Expands exponential notation (`1e-7`, `1.5E3`) to a plain fixed-point string by
           * shifting the decimal point, never via a lossy float round-trip. A non-exponential
           * input is returned unchanged.
           */
          private static expandExponential(raw: string): string {
            const m = /^([+-]?)(\d*)(?:\.(\d*))?[eE]([+-]?\d+)$/.exec(raw);
            if (m === null) {
              return raw;
            }
            const sign = m[1] === '-' ? '-' : '';
            const intDigits = m[2] ?? '';
            const fracDigits = m[3] ?? '';
            const exp = parseInt(m[4]!, 10);
            let mantissa = intDigits + fracDigits;
            // Position of the decimal point measured from the left of `mantissa`.
            let point = intDigits.length + exp;
            if (point <= 0) {
              mantissa = '0'.repeat(1 - point) + mantissa;
              point = 1;
            } else if (point >= mantissa.length) {
              mantissa = mantissa + '0'.repeat(point - mantissa.length);
            }
            const intPart = mantissa.slice(0, point);
            const fracPart = mantissa.slice(point);
            return fracPart.length > 0 ? `${sign}${intPart}.${fracPart}` : `${sign}${intPart}`;
          }

          private toBigIntScaled(scale: number): bigint {
            const negative = this.value.startsWith('-');
            const digits = this.value.replace(/^-/, '');
            const dot = digits.indexOf('.');
            const intPart = dot < 0 ? digits : digits.slice(0, dot);
            const fracPart = dot < 0 ? '' : digits.slice(dot + 1);
            const padded = (fracPart + '0'.repeat(scale)).slice(0, scale);
            const combined = intPart + padded;
            const magnitude = BigInt(combined === '' ? '0' : combined);
            return negative ? -magnitude : magnitude;
          }

          private static scaleOf(d: Decimal): number {
            const dot = d.value.indexOf('.');
            return dot < 0 ? 0 : d.value.length - dot - 1;
          }

          private static fromScaled(scaled: bigint, scale: number): Decimal {
            const negative = scaled < 0n;
            let digits = (negative ? -scaled : scaled).toString();
            if (scale === 0) {
              return new Decimal((negative ? '-' : '') + digits);
            }
            digits = digits.padStart(scale + 1, '0');
            const intPart = digits.slice(0, digits.length - scale);
            const fracPart = digits.slice(digits.length - scale);
            return new Decimal(`${negative ? '-' : ''}${intPart}.${fracPart}`);
          }

          add(other: Decimal): Decimal {
            const scale = Math.max(Decimal.scaleOf(this), Decimal.scaleOf(other));
            return Decimal.fromScaled(this.toBigIntScaled(scale) + other.toBigIntScaled(scale), scale);
          }

          subtract(other: Decimal): Decimal {
            const scale = Math.max(Decimal.scaleOf(this), Decimal.scaleOf(other));
            return Decimal.fromScaled(this.toBigIntScaled(scale) - other.toBigIntScaled(scale), scale);
          }

          multiply(other: Decimal | number): Decimal {
            // A `number` factor must be an exact integer scalar (e.g. a quantity); a
            // fractional float would reintroduce the lossiness Decimal exists to avoid.
            const right = typeof other === 'number' ? Decimal.fromInt(other) : other;
            const scale = Decimal.scaleOf(this) + Decimal.scaleOf(right);
            return Decimal.fromScaled(this.toBigIntScaled(Decimal.scaleOf(this)) * right.toBigIntScaled(Decimal.scaleOf(right)), scale);
          }

          /**
           * Extra decimal places (beyond the dividend's own scale) `divide` rounds to. Unlike
           * add/subtract/multiply, division rarely terminates exactly, so this picks a fixed guard
           * precision rather than exposing a caller-supplied one — the same fixed-precision idea as
           * the BCMath-backed PHP Decimal's division, though not byte-identical: PHP's `bcdiv` uses an
           * ABSOLUTE scale (a fixed total number of fractional digits, truncated) set once on the
           * value, whereas this guards RELATIVE to each divide's own dividend scale and rounds
           * half-away-from-zero — so the two runtimes' division results can differ in their last digit
           * and place count. Each target's Decimal is a self-contained runtime; only value-object
           * scalar division's demand-gated EMISSION is shared across targets, not the arithmetic
           * itself (mirroring how C#'s native `decimal` and Rust's `rust_decimal` also diverge from
           * both).
           */
          private static readonly DIVISION_GUARD_DIGITS = 10;

          divide(other: Decimal | number): Decimal {
            const right = typeof other === 'number' ? Decimal.fromInt(other) : other;
            const rightScale = Decimal.scaleOf(right);
            const denominator = right.toBigIntScaled(rightScale);
            if (denominator === 0n) {
              throw new DomainInvariantViolationError('Decimal', 'division by zero');
            }
            const resultScale = Decimal.scaleOf(this) + Decimal.DIVISION_GUARD_DIGITS;
            const numerator = this.toBigIntScaled(resultScale + rightScale);
            const negative = (numerator < 0n) !== (denominator < 0n);
            const absNumerator = numerator < 0n ? -numerator : numerator;
            const absDenominator = denominator < 0n ? -denominator : denominator;
            const quotient = absNumerator / absDenominator;
            const remainder = absNumerator % absDenominator;
            // Round half-away-from-zero.
            const rounded = remainder * 2n >= absDenominator ? quotient + 1n : quotient;
            return Decimal.fromScaled(negative ? -rounded : rounded, resultScale);
          }

          compareTo(other: Decimal): number {
            const scale = Math.max(Decimal.scaleOf(this), Decimal.scaleOf(other));
            const a = this.toBigIntScaled(scale);
            const b = other.toBigIntScaled(scale);
            return a < b ? -1 : a > b ? 1 : 0;
          }

          equals(other: Decimal): boolean {
            return this.value === other.value;
          }

          toString(): string {
            return this.value;
          }
        }

        /** A branded ISO-8601 instant: a string that cannot be confused with a plain string. */
        export type Instant = string & { readonly __brand: 'Instant' };

        export const Instant = {
          /** The current instant, as an ISO-8601 UTC string. */
          now(): Instant {
            return new Date().toISOString() as Instant;
          },
          /** Wraps a raw ISO-8601 string as an Instant. */
          of(iso: string): Instant {
            return iso as Instant;
          },
        };

        /** Structural-equality helpers shared by every value object. */
        export function structuralEquals(a: unknown, b: unknown): boolean {
          if (a === b) {
            return true;
          }
          if (a === null || b === null || a === undefined || b === undefined) {
            return false;
          }
          if (typeof (a as { equals?: unknown }).equals === 'function') {
            return (a as { equals(other: unknown): boolean }).equals(b);
          }
          if (Array.isArray(a) && Array.isArray(b)) {
            return a.length === b.length && a.every((x, i) => structuralEquals(x, b[i]));
          }
          if (a instanceof Set && b instanceof Set) {
            if (a.size !== b.size) {
              return false;
            }
            for (const x of a) {
              if (![...b].some((y) => structuralEquals(x, y))) {
                return false;
              }
            }
            return true;
          }
          if (a instanceof Map && b instanceof Map) {
            if (a.size !== b.size) {
              return false;
            }
            for (const [k, v] of a) {
              if (!b.has(k) || !structuralEquals(v, b.get(k))) {
                return false;
              }
            }
            return true;
          }
          return false;
        }

        /** Base for value objects: equality by component value, in declaration order. */
        export abstract class ValueObject {
          protected abstract equalityComponents(): readonly unknown[];

          equals(other: unknown): boolean {
            if (other === null || other === undefined || other.constructor !== this.constructor) {
              return false;
            }
            const mine = this.equalityComponents();
            const theirs = (other as ValueObject).equalityComponents();
            return mine.length === theirs.length && mine.every((c, i) => structuralEquals(c, theirs[i]));
          }
        }

        /**
         * The default total order used by `Range`. Handles the orderable element types Koine
         * maps onto a primitive — `number` (Int), branded `string` (Instant), and a value object
         * exposing `compareTo` (Decimal, and user value objects) — so a `Range<Int>`,
         * `Range<Instant>`, and `Range<Decimal>` all work with no caller-supplied comparator.
         */
        export function defaultCompare<T>(a: T, b: T): number {
          if (a !== null && a !== undefined && typeof (a as { compareTo?: unknown }).compareTo === 'function') {
            return (a as unknown as { compareTo(other: T): number }).compareTo(b);
          }
          if (typeof a === 'number' && typeof b === 'number') {
            return a < b ? -1 : a > b ? 1 : 0;
          }
          if (typeof a === 'string' && typeof b === 'string') {
            return a < b ? -1 : a > b ? 1 : 0;
          }
          throw new DomainInvariantViolationError('Range', 'element type is not orderable');
        }

        /**
         * A closed interval [start, end] over an orderable type, with containment and overlap.
         * The element type need not implement `compareTo`: an optional `compare` function defaults
         * to `defaultCompare`, which orders `number`, `string` (incl. branded `Instant`), and any
         * value exposing `compareTo`. This lets a `Range<number>`/`Range<Instant>` type-check.
         */
        export class Range<T> {
          readonly start: T;
          readonly end: T;
          private readonly compare: (a: T, b: T) => number;

          constructor(start: T, end: T, compare: (a: T, b: T) => number = defaultCompare) {
            this.compare = compare;
            if (compare(start, end) > 0) {
              throw new DomainInvariantViolationError('Range', 'start must be less than or equal to end');
            }
            this.start = start;
            this.end = end;
          }

          /** True when value lies within [start, end] inclusive. */
          contains(value: T): boolean {
            return this.compare(value, this.start) >= 0 && this.compare(value, this.end) <= 0;
          }

          /** True when this range shares at least one point with other. */
          overlaps(other: Range<T>): boolean {
            return this.compare(this.start, other.end) <= 0 && this.compare(other.start, this.end) <= 0;
          }

          equals(other: Range<T>): boolean {
            return structuralEquals(this.start, other.start) && structuralEquals(this.end, other.end);
          }
        }
        """;

    /// <summary>
    /// A dependency-cruiser config (emitted under <c>--layout layerFirst --emit-arch-test</c>, #2111) that
    /// fails when a domain module imports the infrastructure layer or its runtime. Run it with
    /// <c>npx depcruise --config .dependency-cruiser.cjs domain infrastructure</c>.
    /// </summary>
    public const string ArchRuleSource =
        """
        // <auto-generated/>
        // Layer-boundary rule: the domain layer must not depend on the infrastructure layer.
        module.exports = {
          forbidden: [
            {
              name: 'domain-must-not-depend-on-infrastructure',
              severity: 'error',
              from: { path: '^domain/' },
              to: { path: '^(infrastructure/|infrastructure-runtime)' },
            },
          ],
        };

        """;

    /// <summary>
    /// Appended to the infrastructure runtime only when the model declares a <c>versioned</c> aggregate
    /// (#2102), so a model without one stays byte-identical. The TS analogue of C#'s
    /// <c>ConcurrencyConflictException</c>.
    /// </summary>
    public const string ConcurrencyConflictSource =
        """
        /** Thrown when a versioned aggregate is saved against a stale expected version. */
        export class ConcurrencyConflictError extends Error {
          readonly typeName: string;
          readonly expectedVersion: number;
          readonly actualVersion: number;

          constructor(type: string, expected: number, actual: number) {
            super(`Concurrency conflict on ${type}: expected version ${expected}, found ${actual}.`);
            this.name = 'ConcurrencyConflictError';
            this.typeName = type;
            this.expectedVersion = expected;
            this.actualVersion = actual;
          }
        }
        """;

    /// <summary>
    /// The full source of the shared infrastructure-runtime module (issue #241). Dependency-light, no
    /// third-party imports, <c>tsc --strict</c>-clean. Emitted once, only when the Infrastructure layer
    /// is requested. Holds the persistence seam (<c>AggregateStore</c> + <c>InMemoryStore</c>), the
    /// transactional-outbox primitives (<c>OutboxMessage</c>, <c>OutboxStore</c>, <c>InMemoryOutboxStore</c>,
    /// <c>IntegrationEventHandler</c>), and the command-pipeline behavior types (<c>PipelineBehavior</c>,
    /// <c>Validator</c>, <c>ValidationError</c>).
    /// </summary>
    public const string InfrastructureSource =
        """
        // <auto-generated/>
        // Koine TypeScript infrastructure runtime: shared, dependency-light persistence,
        // outbox and command-pipeline primitives, emitted once when --layers infrastructure is set.
        import { Instant } from './runtime';

        /**
         * The persistence port over an aggregate root identified by `TId`. The generated
         * `<Root>Repository` is written against this interface, never a concrete store — drop in a
         * database-backed `AggregateStore` to make the generated stack persistent. The default
         * (`InMemoryStore`) keeps aggregates in a Map and is runnable in tests out of the box.
         */
        export interface AggregateStore<TId, TEntity> {
          get(id: TId): Promise<TEntity | undefined>;
          all(): Promise<readonly TEntity[]>;
          add(entity: TEntity): Promise<void>;
          update(entity: TEntity): Promise<void>;
          remove(entity: TEntity): Promise<void>;
        }

        /**
         * The zero-dependency in-memory `AggregateStore`: aggregates live in a Map keyed by a string
         * form of their identity (a strongly-typed id value object's `value`, or the id itself). It is
         * the runnable default and a test double — NOT a production datastore.
         */
        export class InMemoryStore<TId, TEntity> implements AggregateStore<TId, TEntity> {
          private readonly entities = new Map<string, TEntity>();

          constructor(
            private readonly identify: (entity: TEntity) => TId,
            private readonly keyOf: (id: TId) => string = InMemoryStore.defaultKey,
          ) {}

          private static defaultKey(id: unknown): string {
            if (id !== null && typeof id === 'object' && 'value' in id) {
              return String((id as { value: unknown }).value);
            }
            return String(id);
          }

          get(id: TId): Promise<TEntity | undefined> {
            return Promise.resolve(this.entities.get(this.keyOf(id)));
          }

          all(): Promise<readonly TEntity[]> {
            return Promise.resolve<readonly TEntity[]>([...this.entities.values()]);
          }

          add(entity: TEntity): Promise<void> {
            this.entities.set(this.keyOf(this.identify(entity)), entity);
            return Promise.resolve();
          }

          update(entity: TEntity): Promise<void> {
            this.entities.set(this.keyOf(this.identify(entity)), entity);
            return Promise.resolve();
          }

          remove(entity: TEntity): Promise<void> {
            this.entities.delete(this.keyOf(this.identify(entity)));
            return Promise.resolve();
          }
        }

        /**
         * A persisted, serialized integration event awaiting dispatch (the transactional-outbox row).
         * Written in the same `saveChanges` as the aggregate change so an event is never lost on commit;
         * `processedOn` is stamped once the dispatcher has delivered it.
         */
        export class OutboxMessage {
          readonly id: string;
          readonly type: string;
          readonly payload: string;
          readonly occurredOn: Instant;
          processedOn: Instant | undefined;

          constructor(type: string, payload: string, occurredOn: Instant = Instant.now()) {
            this.id = OutboxMessage.newId();
            this.type = type;
            this.payload = payload;
            this.occurredOn = occurredOn;
            this.processedOn = undefined;
          }

          /** Serializes an integration event into an opaque outbox row (type name + JSON payload). */
          static from(integrationEvent: object): OutboxMessage {
            const typeName = (integrationEvent as { constructor: { name: string } }).constructor.name;
            return new OutboxMessage(typeName, JSON.stringify(integrationEvent));
          }

          private static newId(): string {
            return typeof crypto !== 'undefined' && 'randomUUID' in crypto
              ? crypto.randomUUID()
              : `${Date.now()}-${Math.random().toString(16).slice(2)}`;
          }
        }

        /** The persistence port for outbox rows; `InMemoryOutboxStore` is the runnable default. */
        export interface OutboxStore {
          add(message: OutboxMessage): Promise<void>;
          unprocessed(): Promise<readonly OutboxMessage[]>;
          markProcessed(message: OutboxMessage): Promise<void>;
        }

        /** The zero-dependency in-memory `OutboxStore`: rows live in an array, ordered by insertion. */
        export class InMemoryOutboxStore implements OutboxStore {
          private readonly messages: OutboxMessage[] = [];

          add(message: OutboxMessage): Promise<void> {
            this.messages.push(message);
            return Promise.resolve();
          }

          unprocessed(): Promise<readonly OutboxMessage[]> {
            return Promise.resolve<readonly OutboxMessage[]>(this.messages.filter((m) => m.processedOn === undefined));
          }

          markProcessed(message: OutboxMessage): Promise<void> {
            message.processedOn = Instant.now();
            return Promise.resolve();
          }
        }

        /**
         * Delivers a drained integration event (as its persisted outbox row) to its in-process
         * subscribers. The publisher stays decoupled from its subscribers: the consumer implements this
         * single seam to fan out to their handlers.
         */
        export interface IntegrationEventHandler {
          handle(message: OutboxMessage): Promise<void>;
        }

        /**
         * One step in the command pipeline: it receives the request and a `next` continuation and either
         * short-circuits (e.g. a failed validation) or delegates to `next`. The MediatR-style behavior
         * the C# emitter renders as `IPipelineBehavior`, expressed idiomatically as a function.
         */
        export type PipelineBehavior<TRequest, TResponse> = (
          request: TRequest,
          next: () => Promise<TResponse>,
        ) => Promise<TResponse>;

        /** A request validator: returns the validation errors for a request (empty when valid). */
        export interface Validator<TRequest> {
          validate(request: TRequest): readonly string[];
        }

        /** Thrown by the validation behavior when a request fails one or more validators. */
        export class ValidationError extends Error {
          readonly errors: readonly string[];

          constructor(errors: readonly string[]) {
            super(`Validation failed: ${errors.join('; ')}`);
            this.name = 'ValidationError';
            this.errors = errors;
          }
        }

        /** Runs a request through the given behaviors (outermost first) ending at `handler`. */
        export function runPipeline<TRequest, TResponse>(
          behaviors: readonly PipelineBehavior<TRequest, TResponse>[],
          request: TRequest,
          handler: () => Promise<TResponse>,
        ): Promise<TResponse> {
          let next = handler;
          for (let i = behaviors.length - 1; i >= 0; i--) {
            const behavior = behaviors[i]!;
            const downstream = next;
            next = () => behavior(request, downstream);
          }
          return next();
        }
        """;
}
