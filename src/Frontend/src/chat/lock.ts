import type { Message } from '../api/client';

/** What the lock on a line needs to know about it. */
type Locked = Pick<Message, 'encrypted' | 'legacyOmemo'>;

/** The lock, and which OMEMO it stands for where that is the older one. */
export function lockText(message: Locked): string {
    return message.legacyOmemo ? '\u{1F512} encrypted (older OMEMO)' : '\u{1F512} encrypted';
}

/**
 * What the older one leaves open, for whoever wonders about the two words.
 *
 * Only on a line that has the lock: on any other it would say that something
 * about it was encrypted.
 */
export function lockHint(message: Locked): string {
    return message.encrypted && message.legacyOmemo
               ? '\nThe text was encrypted. Which line it answers or corrects was not.'
               : '';
}
