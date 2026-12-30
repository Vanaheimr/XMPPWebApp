// The XML debug trace of the page - src/chat/stanzas.ts, checked without a browser.
//
//   npm test

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

import { StanzaList } from '../src/chat/stanzas.ts';


const stanza = seq => ({ seq, timestamp: '2026-12-30T12:00:00Z', direction: 'in', xml: `<message id='m${seq}'/>` });
const seqs   = list => list.items.map(item => item.seq);

describe('StanzaList', () => {

    it('keeps as many as the server does', () => {

        const list = new StanzaList();

        list.replace({ capacity: 3, seq: 2, stanzas: [stanza(1), stanza(2)] });

        for (const seq of [3, 4, 5])
            assert.equal(list.add(stanza(seq)), true);

        assert.deepEqual(seqs(list), [3, 4, 5]);

    });

    it('does not show one twice that the event stream replays', () => {

        const list = new StanzaList();

        list.replace({ capacity: 10, seq: 2, stanzas: [stanza(1), stanza(2)] });

        assert.equal(list.add(stanza(2)), false);
        assert.equal(list.add(stanza(3)), true);
        assert.equal(list.add(stanza(3)), false);

        assert.deepEqual(seqs(list), [1, 2, 3]);

    });

    it('does not bring back what was cleared', () => {

        const list = new StanzaList();

        list.replace({ capacity: 10, seq: 2, stanzas: [stanza(1), stanza(2)] });
        list.replace({ capacity: 10, seq: 2, stanzas: [] });

        assert.equal(list.add(stanza(2)), false, 'the replay of a stanza that was thrown away');
        assert.equal(list.add(stanza(3)), true);

        assert.deepEqual(seqs(list), [3]);

    });

    it('forgets everything at sign-out', () => {

        const list = new StanzaList();

        list.replace({ capacity: 10, seq: 2, stanzas: [stanza(1), stanza(2)] });
        list.clear();

        assert.deepEqual(seqs(list), []);

    });

    it('starts over with a server that was started again', () => {

        const list = new StanzaList();

        list.replace({ capacity: 10, seq: 900, stanzas: [stanza(900)] });
        list.replace({ capacity: 10, seq: 1,   stanzas: [stanza(1)] });

        assert.equal(list.add(stanza(2)), true);
        assert.deepEqual(seqs(list), [1, 2]);

    });

});
