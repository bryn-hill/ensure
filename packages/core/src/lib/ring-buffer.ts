/** Fixed-size buffer that keeps the newest items, oldest first in toArray(). */
export class RingBuffer<T> {
  private items: (T | undefined)[];
  private next = 0;
  private count = 0;

  constructor(readonly capacity: number) {
    if (capacity < 1) throw new Error('RingBuffer capacity must be at least 1');
    this.items = new Array<T | undefined>(capacity);
  }

  get size(): number {
    return this.count;
  }

  push(item: T): void {
    this.items[this.next] = item;
    this.next = (this.next + 1) % this.capacity;
    if (this.count < this.capacity) this.count++;
  }

  toArray(): T[] {
    const result: T[] = [];
    const start = (this.next - this.count + this.capacity) % this.capacity;
    for (let i = 0; i < this.count; i++) result.push(this.items[(start + i) % this.capacity] as T);
    return result;
  }

  clear(): void {
    this.items = new Array<T | undefined>(this.capacity);
    this.next = 0;
    this.count = 0;
  }
}
