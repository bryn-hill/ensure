import { Directive, input } from '@angular/core';

/**
 * Marks a feature so every click on it counts as a use:
 * `<button ensureFeature="orders.bulk-edit">` or with an action: `<button ensureFeature="orders.export" ensureFeatureAction="csv">`.
 * Same as writing `data-ensure-feature="orders.bulk-edit"` yourself.
 */
@Directive({
  selector: '[ensureFeature]',
  host: {
    '[attr.data-ensure-feature]': 'ensureFeature()',
    '[attr.data-ensure-action]': 'ensureFeatureAction() ?? null',
  },
})
export class EnsureFeatureDirective {
  readonly ensureFeature = input.required<string>();
  readonly ensureFeatureAction = input<string | undefined>(undefined);
}
