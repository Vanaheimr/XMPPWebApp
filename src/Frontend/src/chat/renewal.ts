import type { EncryptionRenewed } from '../api/client';

/** What is asked before encryption with somebody is set up again. */
export function renewalQuestion(jid: string): string {
    return `Set up encryption with ${jid} again?\n\n` +
           'This helps when messages between you can no longer be read, for example after one of you restored a backup. ' +
           'It sends them an invisible message and changes nothing else.\n\n' +
           'What could not be read so far stays unreadable and has to be sent again.';
}

/**
 * What came of it, for whoever pressed the button.
 *
 * No session at all is not a failure: then nothing was broken, and the next
 * encrypted message begins one. And "set up again" is all that is claimed -
 * whether the other side can read now shows only in what they write back.
 */
export function renewalOutcome(jid: string, outcome: EncryptionRenewed): { level: 'info' | 'warning'; text: string } {

    const { renewed, skipped } = outcome;

    if (renewed === 0 && skipped.length === 0)
        return {
            level: 'info',
            text:  `There is no encrypted session with ${jid} yet, so there was nothing to set up again. The next encrypted message begins one.`
        };

    const done = renewed === 0
                     ? `Encryption with ${jid} could not be set up again.`
                     : `Encryption with ${jid} was set up again, for ${devices(renewed)}.`;

    if (skipped.length === 0)
        return { level: 'info', text: done };

    return {
        level: 'warning',
        text:  `${done} Left as it was: ${skipped.map(({ device, reason }) => `device ${device} (${reason})`).join(', ')}.`
    };

}

function devices(count: number): string {
    return count === 1 ? 'one device' : `${count} devices`;
}
