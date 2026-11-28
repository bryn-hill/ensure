import { HttpClient } from '@angular/common/http';
import { Component, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { BugReporter } from '@ensure/bug-reporter';
import { API } from './app.config';

interface Invoice { customer: string; number: string; amount: string; status: string }

@Component({
  selector: 'app-billing',
  imports: [FormsModule],
  template: `
    <main class="page">
      <div class="cards">
        <section class="card"><h4>Outstanding invoices</h4><div class="big">£12,480.00</div><p>Across 18 customers this month</p></section>
        <section class="card"><h4>Next payout</h4><div class="big">Dec 02</div><p>Bank account <span class="account-number">GB29 NWBK 6016 1331 9268 19</span></p></section>
        <section class="card"><h4>Overdue</h4><div class="big warn">£860.50</div><p>1 customer, oldest 14 days</p></section>
      </div>

      <section class="panel">
        <div class="panel-head"><h3>Invoices</h3>
          <button (click)="load()">Reload</button>
          <button (click)="loadRates()">Convert currency</button>
          <button class="danger" (click)="crash()">Trigger an error</button>
        </div>
        <table>
          <thead><tr><th>Customer</th><th>Invoice</th><th>Amount</th><th>Status</th></tr></thead>
          <tbody>
            @for (i of invoices(); track i.number) {
              <tr><td>{{ i.customer }}</td><td>{{ i.number }}</td><td>{{ i.amount }}</td><td><span class="status" [class]="i.status">{{ i.status }}</span></td></tr>
            }
          </tbody>
        </table>
      </section>

      <section class="panel form">
        <h3>Billing contact</h3>
        <label>Email <input name="email" [(ngModel)]="email" /></label>
        <label>Card number <input name="card" [(ngModel)]="card" /></label>
        <label>Password <input name="pw" type="password" value="hunter2-secret" /></label>
        <label>Notes <textarea name="notes" [(ngModel)]="notes"></textarea></label>
        <button class="primary" (click)="reporter.open()">Open the bug reporter</button>
      </section>
    </main>
  `,
})
export class Billing {
  private http = inject(HttpClient);
  protected reporter = inject(BugReporter);
  protected invoices = signal<Invoice[]>([
    { customer: 'Hendricks Ltd', number: 'INV-2291', amount: '£1,200.00', status: 'Paid' },
    { customer: 'Marlow Foods', number: 'INV-2292', amount: '£860.50', status: 'Overdue' },
    { customer: 'Orbit Studio', number: 'INV-2293', amount: '£2,310.00', status: 'Draft' },
  ]);
  protected email = 'jane.cooper@acme.example';
  protected card = '4242 4242 4242 4242';
  protected notes = 'Customer asked to switch invoices to EUR.';

  constructor() { this.load(); }

  load() {
    this.http.get<Invoice[]>(`${API}/api/demo/invoices?status=all`).subscribe({ next: v => this.invoices.set(v), error: () => {} });
  }
  loadRates() {
    console.warn('currency missing on row 2, defaulting to GBP');
    this.http.get(`${API}/api/demo/rates?base=GBP`).subscribe({ error: () => console.error('Rates service failed') });
  }
  crash() {
    const row: { currency?: { code: string } } = {};
    // Real bug for the demo: unhandled TypeError.
    setTimeout(() => { console.log('formatting', row.currency!.code); });
  }
}
