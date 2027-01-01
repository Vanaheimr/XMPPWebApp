// What the lock on a line says - src/chat/lock.ts, checked without a browser.
//
//   npm test

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

import { lockHint, lockText } from '../src/chat/lock.ts';


describe('the lock on a line', () => {

    it('says nothing extra about the newer OMEMO', () => {
        assert.equal(lockText({ encrypted: true, legacyOmemo: false }), '\u{1F512} encrypted');
        assert.equal(lockHint({ encrypted: true, legacyOmemo: false }), '');
    });

    it('names the older one, and what it leaves open', () => {
        assert.match(lockText({ encrypted: true, legacyOmemo: true }), /older OMEMO/);
        assert.match(lockHint({ encrypted: true, legacyOmemo: true }), /answers or corrects was not/);
    });

    it('promises nothing about a line in the clear', () => {
        assert.equal(lockHint({ encrypted: false, legacyOmemo: true  }), '');
        assert.equal(lockHint({ encrypted: false, legacyOmemo: false }), '');
    });

});
