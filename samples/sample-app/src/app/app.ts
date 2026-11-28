import { HttpClient } from '@angular/common/http';
import { Component, inject, signal } from '@angular/core';
import { EnsureIdentity } from '@ensure/diagnostics';

interface Product {
  id: number;
  name: string;
  price: number;
}

@Component({
  selector: 'app-root',
  template: `
    <header>
      <strong>Sample shop</strong>
      <span>{{ identity.persona()?.name ?? 'You (Admin)' }}</span>
    </header>
    <main>
      <p>Click the buttons, then open the panel with Ctrl Shift D or the Ensure pill.</p>
      <div class="actions">
        <button type="button" (click)="load()">Load products</button>
        <button type="button" (click)="save()">Save order</button>
        <button type="button" (click)="slowSearch()">Search “acme”</button>
        <button type="button" (click)="refund()">Refund last order</button>
        <button type="button" (click)="boom()">Break something</button>
        <button type="button" (click)="clientError()">Throw in the browser</button>
      </div>
      @if (canRefund()) {
        <p class="ok">Refund controls are visible for this role.</p>
      } @else {
        <p class="muted">Refund controls are hidden for this role.</p>
      }
      <p>{{ status() }}</p>
      <ul>
        @for (p of products(); track p.id) { <li>{{ p.name }} · {{ p.price }}</li> }
      </ul>
    </main>
  `,
  styles: `
    :host { font-family: system-ui, sans-serif; display: block; }
    header { display: flex; justify-content: space-between; padding: 16px 24px; background: #0d1b3d; color: white; }
    main { padding: 24px; }
    .actions { display: flex; gap: 8px; flex-wrap: wrap; }
    button { height: 36px; padding: 0 14px; border-radius: 8px; border: 1px solid #d1d5db; background: white; cursor: pointer; }
    .ok { color: #15803d; } .muted { color: #6b7280; }
  `,
})
export class App {
  private readonly http = inject(HttpClient);
  protected readonly identity = inject(EnsureIdentity);
  protected readonly products = signal<Product[]>([]);
  protected readonly status = signal('');
  // The app's own role check follows the persona when one is active.
  protected readonly canRefund = () => this.identity.hasRole('Billing.ReadWrite', ['Admin', 'Billing.ReadWrite']);

  load() {
    this.http.get<Product[]>('/api/products').subscribe((p) => this.products.set(p));
  }

  save() {
    this.http
      .post<{ id: number }>('/api/orders', { productIds: [1, 2, 3], customerEmail: 'bryn@example.com', cardNumber: '4111 1111 1111 1111' })
      .subscribe((o) => this.status.set(`Order ${o.id} saved`));
  }

  slowSearch() {
    this.http.get<Product[]>('/api/products/search', { params: { q: 'acme' } }).subscribe((p) => this.products.set(p));
  }

  refund() {
    this.http.post('/api/orders/refund', {}).subscribe({
      next: () => this.status.set('Refunded'),
      error: (e) => this.status.set(`Refund failed: ${e.status}`),
    });
  }

  boom() {
    this.http.get('/api/boom').subscribe({ error: () => this.status.set('The server failed') });
  }

  clientError() {
    const order: { lines?: { qty: number }[] } = {};
    console.warn('About to read lines of an empty order');
    this.status.set(String(order.lines![0].qty));
  }
}
