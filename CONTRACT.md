# Ensure shared core contract (owned by the diagnostics thread)

Repo layout (bryn-hill/ensure, one monorepo):

```
angular.json, package.json, tsconfig.json      (root Angular workspace, newProjectRoot "packages")
packages/core           -> @ensure/core
packages/diagnostics    -> @ensure/diagnostics
packages/flags          -> @ensure/flags
packages/bug-reporter   -> @ensure/bug-reporter
packages/analytics      -> @ensure/analytics
dotnet/Ensure.sln
dotnet/src/Ensure.Core, Ensure.Diagnostics, Ensure.Flags, Ensure.BugReports, Ensure.Analytics
dotnet/tests/<Project>.Tests
```

Diagnostics thread owns the root workspace files, packages/core and dotnet/src/Ensure.Core.
Each tool thread adds its own project entry to angular.json and its csproj to Ensure.sln.

## Versions

- Libraries target **net8.0** (consumable from .NET 8, 9 and 10 apps). SDK 10 builds net8.0 fine
  (targeting pack comes from nuget.org). Test projects may target net8.0 or net10.0.
- Angular workspace on **Angular 20**; library peerDependencies `"@angular/core": ">=20.0.0"`.
  Standalone APIs and signals only, no NgModules.

## .NET: namespace `Ensure.Core`

```csharp
public interface IEnsureBuilder { IServiceCollection Services { get; } EnsureOptions Options { get; } }
public sealed class EnsureBuilder : IEnsureBuilder { ... }

// services.AddEnsure(o => { o.AppName = "Orders"; }) -> IEnsureBuilder
public static IEnsureBuilder AddEnsure(this IServiceCollection services, Action<EnsureOptions>? configure = null);

public sealed class EnsureOptions {
  string BasePath = "/_ensure"; string? AppName; string? Release;
  RedactionOptions Redaction;              // Headers, SensitiveKeys, Patterns
  List<string> AccessRoles = ["Ensure.Access"];  // who may use dev/support endpoints outside Development
  bool AllowAnonymousInDevelopment = true;
}

// A tool registers a module; app.MapEnsure() maps BasePath and calls each module under BasePath/{Name}
public interface IEnsureEndpointModule { string Name { get; } void Map(RouteGroupBuilder group); }
public static IEnsureBuilder AddEndpointModule<T>(this IEnsureBuilder b) where T : class, IEnsureEndpointModule;
public static RouteGroupBuilder MapEnsure(this IEndpointRouteBuilder app);

// Opt-in gate for support/dev endpoints (flag evaluation endpoints stay public):
public static TBuilder RequireEnsureAccess<TBuilder>(this TBuilder b) where TBuilder : IEndpointConventionBuilder;
//   Development + AllowAnonymousInDevelopment -> allowed; otherwise user must hold one of AccessRoles, else 404.

public interface IEnsureRedactor {
  string RedactText(string? text);                         // bearer tokens, JWTs, emails, card numbers, custom patterns
  IDictionary<string,string> RedactHeaders(IEnumerable<KeyValuePair<string,string>> headers);
  bool IsSensitiveKey(string key);                         // password, secret, token, apikey, connectionstring ...
}
public sealed class RingBuffer<T> { RingBuffer(int capacity); void Add(T); T[] Snapshot(); int Count; void Clear(); }

public static class EnsureHeaders {
  TraceId = "x-ensure-trace-id"; Persona = "x-ensure-persona"; Session = "x-ensure-session";
}
```

Tools add `ensure.AddDiagnostics()`, `ensure.AddFlags()`, `ensure.AddBugReports()`, `ensure.AddAnalytics()` as extensions on IEnsureBuilder,
each calling `AddEndpointModule<...>()`. Middleware stays per tool (`app.UseEnsureDiagnostics()` etc).

## Angular: `@ensure/core`

```ts
export interface EnsureConfig {
  appName: string; environment?: string; release?: string;
  endpoint?: string;            // default '/_ensure'
  redaction?: RedactionConfig;
}
export interface RedactionConfig {
  headers?: string[]; keys?: string[];
  patterns?: { name: string; regex: RegExp; replacement?: string }[];
  selectors?: { redact?: string[]; scramble?: string[]; keep?: string[] };
}
export const ENSURE_CONFIG: InjectionToken<Required<Pick<EnsureConfig,'appName'|'endpoint'>> & EnsureConfig>;

export interface EnsureFeature { kind: string; providers: (Provider | EnvironmentProviders)[] }
export function provideEnsure(config: EnsureConfig, ...features: EnsureFeature[]): EnvironmentProviders;
// tools export withDiagnostics(), withFlags(), withBugReporter(), withAnalytics() returning EnsureFeature

export const ensureInterceptor: HttpInterceptorFn;
// app adds provideHttpClient(withInterceptors([ensureInterceptor])); it stamps W3C traceparent,
// records NetworkEntry in EnsureCapture, and runs ENSURE_REQUEST_DECORATORS.
export const ENSURE_REQUEST_DECORATORS: InjectionToken<((req: HttpRequest<unknown>) => HttpRequest<unknown>)[]>; // multi

// Tools feed context to each other without a package dependency (flags -> bug reporter, diagnostics).
// Flags contributes { flags, experiments }. Throw-safe: collectEnsureContext skips failures into `_errors`.
export type EnsureContextSections = Record<string, Record<string, unknown>>;
export type EnsureContextContributor = () => EnsureContextSections | Promise<EnsureContextSections>;
export const ENSURE_CONTEXT_CONTRIBUTORS: InjectionToken<EnsureContextContributor[]>; // multi
export function collectEnsureContext(contributors): Promise<EnsureContextSections>;

export class RingBuffer<T> { constructor(capacity: number); push(item: T): void; toArray(): T[]; clear(): void; size: number }

@Injectable({ providedIn: 'root' }) export class EnsureCapture {
  readonly console: Signal<ConsoleEntry[]>; readonly network: Signal<NetworkEntry[]>;
  readonly errors: Signal<ErrorEntry[]>;   readonly navigation: Signal<NavigationEntry[]>;
  readonly actions: Signal<UserAction[]>;   // click/submit/navigation, each with its own traceId
  snapshot(): CaptureSnapshot;             // plain copies of all of the above + env info
  clear(): void;
}
@Injectable({ providedIn: 'root' }) export class EnsureRedactor {
  redactText(s: string): string; redactHeaders(h: Record<string,string>): Record<string,string>; redactJson<T>(v: T): T;
}
@Injectable({ providedIn: 'root' }) export class EnsureTrace {
  currentTraceId(): string; newSpanId(): string; traceparent(traceId?: string): string;
}
```

Entries all carry `id`, `timestamp` (epoch ms) and optional `traceId`.
Capture starts when provideEnsure() runs (console patch, window error + unhandledrejection, Router events if present).
