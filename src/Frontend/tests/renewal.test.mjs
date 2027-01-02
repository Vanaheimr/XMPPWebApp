// What setting up encryption again asks and reports - src/chat/renewal.ts,
// checked without a browser.
//
//   npm test

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

import { renewalOutcome, renewalQuestion } from '../src/chat/renewal.ts';


describe('setting up encryption again', () => {

    it('says beforehand that what was lost stays lost', () => {
        assert.match(renewalQuestion('alice@example.org'), /alice@example\.org/);
        assert.match(renewalQuestion('alice@example.org'), /stays unreadable/);
    });

    it('says for how many devices it was done', () => {
        assert.deepEqual(renewalOutcome('alice@example.org', { renewed: 1, skipped: [] }),
                         { level: 'info', text: 'Encryption with alice@example.org was set up again, for one device.' });
        assert.match(renewalOutcome('alice@example.org', { renewed: 3, skipped: [] }).text, /for 3 devices/);
    });

    it('does not call it done where there was nothing to do', () => {
        const { level, text } = renewalOutcome('alice@example.org', { renewed: 0, skipped: [] });
        assert.equal(level, 'info');
        assert.match(text, /no encrypted session/);
    });

    it('names the devices that were left as they were, and why', () => {

        const skipped = [{ device: 42, reason: 'the identity key has changed' }];

        const some = renewalOutcome('alice@example.org', { renewed: 1, skipped });
        assert.equal(some.level, 'warning');
        assert.match(some.text, /for one device\. Left as it was: device 42 \(the identity key has changed\)\./);

        const none = renewalOutcome('alice@example.org', { renewed: 0, skipped });
        assert.equal(none.level, 'warning');
        assert.match(none.text, /could not be set up again\. Left as it was: device 42/);

    });

});
