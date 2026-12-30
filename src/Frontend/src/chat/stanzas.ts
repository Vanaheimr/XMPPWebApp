import type { Stanza, StanzaTrace } from '../api/client';

/**
 * The XML debug trace as this page has it: what the server answered, and what
 * has passed since.
 *
 * Bounded, because the server bounds its own copy — a page left open on a live
 * connection would otherwise collect a keepalive every half minute until the
 * tab runs out of memory.
 */
export class StanzaList {

    /**
     * Oldest first. Replaced rather than pushed into, so that a render can hold
     * on to the array it was given without it changing underneath.
     */
    items: readonly Stanza[] = [];

    /** How many the server keeps right now, and so does this. */
    private limit = 500;

    /**
     * The newest one that is known. Of its own and not read off the list: after
     * a *Clear* the list is empty, and the event stream may still replay what
     * was thrown away.
     */
    private seq = 0;

    /** Takes what the server answered in place of everything there was. */
    replace(trace: Pick<StanzaTrace, 'capacity' | 'seq' | 'stanzas'>): void {
        this.items = trace.stanzas;
        this.limit = trace.capacity;
        this.seq   = trace.seq;
    }

    /** Forgets all of them, at sign-out. */
    clear(): void {
        this.items = [];
        this.seq   = 0;
    }

    /** Adds one that has just passed; false when it is a replay of a known one. */
    add(stanza: Stanza): boolean {

        if (stanza.seq <= this.seq)
            return false;

        this.seq   = stanza.seq;
        this.items = [...this.items, stanza].slice(-this.limit);

        return true;

    }

}
