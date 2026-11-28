import { computed, Directive, effect, inject, input, TemplateRef, ViewContainerRef } from '@angular/core';
import { EnsureFlags } from './flags.service';

/**
 * Renders its template when a flag is on, or when it equals `value`:
 *
 * ```html
 * <new-checkout *ensureFlag="'checkout.new-flow'; else oldCheckout" />
 * <banner *ensureFlag="'pricing.layout'; value: 'B'" />
 * ```
 */
@Directive({ selector: '[ensureFlag]' })
export class EnsureFlagDirective {
  private readonly flags = inject(EnsureFlags);
  private readonly vcr = inject(ViewContainerRef);
  private readonly tpl = inject(TemplateRef<unknown>);

  readonly ensureFlag = input.required<string>();
  /** Value to compare with. Omit it to test for `true`. */
  readonly ensureFlagValue = input<unknown>(true);
  readonly ensureFlagElse = input<TemplateRef<unknown> | null>(null);

  private readonly value = computed(() => this.flags.value<unknown>(this.ensureFlag(), undefined)());
  private shown: 'then' | 'else' | null = null;

  constructor() {
    effect(() => {
      const on = this.value() === this.ensureFlagValue();
      const elseTpl = this.ensureFlagElse();
      const next = on ? 'then' : elseTpl ? 'else' : null;
      if (next === this.shown) return;
      this.vcr.clear();
      if (next === 'then') this.vcr.createEmbeddedView(this.tpl);
      else if (next === 'else') this.vcr.createEmbeddedView(elseTpl!);
      this.shown = next;
    });
  }
}
