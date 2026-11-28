# @ensure/flags

Angular SDK for Ensure feature flags and A/B tests: signals, `*ensureFlag`, `featureGuard()`, live updates over SSE, exposure and metric events, and the same evaluator the .NET SDK uses.

```ts
provideEnsureFlags({ clientKey: 'cli-…' })                     // standalone
provideEnsure({ appName: 'Orders' }, withFlags({ clientKey: 'cli-…' }))  // with the rest of Ensure

readonly newFlow = inject(EnsureFlags).bool('checkout.new-flow');
```

Full guide, including the flags service, the admin UI and A/B testing: [docs/flags.md](../../docs/flags.md).
