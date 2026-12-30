import { api, type Stanza, type StanzaTrace } from '../api/client';
import { store, type StoreEvent } from '../chat/store';
import { html, must, render } from '../html';
import type { Page } from '../router';
import { errorMessage } from '../ui';

// The XML debug view: what actually went over the wire, which is the only
// thing that answers "why did that fail". The console has had it all along
// behind --verbose; this is the same trace, where somebody running the web app
// can read it.
//
// The last ones are always there, because somebody comes here when something
// was odd, and by then it is too late to switch anything on. Recording keeps
// more of them and shows them live. The server empties the SASL exchange out
// before it keeps anything, so no credential reaches this page even when the
// connection negotiated PLAIN.

/**
 * How many are drawn at once, the newest. The list is drawn anew for every
 * stanza that passes, and a recording holds ten times as many; the filter looks
 * through all of them.
 */
const DRAWN = 500;

/** The filter box matches on this, so the needle is lower-cased once. */
function matches(stanza: Stanza, needle: string): boolean {
    return needle === '' || stanza.xml.toLowerCase().includes(needle);
}

/**
 * A stanza's element name, for the label on the left.
 *
 * Read off the text rather than parsed: this runs for every line on every
 * render, the frames are well-formed XML from a library that just serialised
 * them, and what it is used for is a four-letter label. A frame that defeats
 * it says "xml" and loses nothing.
 */
function nameOf(xml: string): string {
    return /^\s*<([a-zA-Z0-9_:-]+)/.exec(xml)?.[1]?.split(':').pop() ?? 'xml';
}

function time(timestamp: string): string {
    const at = new Date(timestamp);
    return at.toLocaleTimeString() + '.' + String(at.getMilliseconds()).padStart(3, '0');
}

export const debugPage: Page = {

    title: 'XML debug',

    async render({ root }) {

        // Whoever opens this page first has no event stream yet, and a recording
        // would show nothing.
        store.start();

        render(root, html`
            <section class="debug">

                <header class="debug-head">
                    <h1><i class="fa-solid fa-code"></i> XML debug</h1>
                    <div class="debug-actions">
                        <input id="filter" type="search" placeholder="Filter, e.g. iq or omemo" aria-label="Filter the stanzas" />
                        <button type="button" class="btn small" id="refresh" title="Show what has passed since">Refresh</button>
                        <button type="button" class="btn small" id="clear" title="Throw away what is kept, before trying something again">Clear</button>
                        <button type="button" class="btn small primary" id="toggle">…</button>
                    </div>
                </header>

                <p id="intro" class="muted small"></p>

                <div id="stanzas" class="stanzas" aria-live="off"></div>

            </section>
        `);

        const intro     = must<HTMLElement>(root, '#intro');
        const list      = must<HTMLElement>(root, '#stanzas');
        const toggle    = must<HTMLButtonElement>(root, '#toggle');
        const refresh   = must<HTMLButtonElement>(root, '#refresh');
        const clear     = must<HTMLButtonElement>(root, '#clear');
        const filter    = must<HTMLInputElement>(root, '#filter');

        let recording          = false;
        let capacity           = 0;
        let recordingCapacity  = 0;

        function draw(): void {

            const needle  = filter.value.trim().toLowerCase();
            const kept    = store.stanzas.items;
            const found   = kept.filter(stanza => matches(stanza, needle));
            const shown   = found.slice(-DRAWN);

            toggle.textContent  = recording ? 'Stop recording' : 'Start recording';
            toggle.className    = recording ? 'btn small danger' : 'btn small primary';
            toggle.title        = recording
                                      ? 'Go back to keeping the last few'
                                      : `Keep up to ${recordingCapacity} stanzas and show them live`;

            // While recording they come by themselves.
            refresh.hidden      = recording;

            intro.textContent = (recording
                ? `Recording: up to ${capacity} stanzas are kept and shown as they pass. `
                : `The last ${capacity} stanzas are always kept. Start recording to keep up to ${recordingCapacity} and to see them live. `)
                + 'In memory only, and with the SASL exchange emptied out. '
                + `${shown.length} of ${kept.length} shown.`;

            if (shown.length === 0) {
                render(list, html`<p class="muted small">${kept.length === 0 ? 'Nothing yet.' : 'Nothing matches the filter.'}</p>`);
                return;
            }

            // At the bottom before the redraw, stay at the bottom after it -
            // which is what somebody watching a live trace wants, and the
            // opposite of what somebody scrolled up reading one wants.
            const atBottom = list.scrollHeight - list.scrollTop - list.clientHeight < 40;

            render(list, html`${shown.map(stanza => html`
                <div class="stanza ${stanza.direction}">
                    <div class="stanza-meta">
                        <span class="arrow">${stanza.direction === 'out' ? '▲' : '▼'}</span>
                        <span class="name">${nameOf(stanza.xml)}</span>
                        <span class="at">${time(stanza.timestamp)}</span>
                    </div>
                    <pre>${stanza.xml}</pre>
                </div>
            `)}`);

            if (atBottom)
                list.scrollTop = list.scrollHeight;

        }

        async function load(trace: Promise<StanzaTrace>): Promise<void> {
            try {

                const answer = await trace;

                recording          = answer.enabled;
                capacity           = answer.capacity;
                recordingCapacity  = answer.recordingCapacity;

                store.stanzas.replace(answer);
                draw();

            }
            catch (error) {
                intro.textContent = errorMessage(error);
            }
        }

        // The newest is what somebody comes for, and it is at the bottom.
        await load(api.debug.stanzas());
        list.scrollTop = list.scrollHeight;

        toggle. addEventListener('click', () => void load(api.debug.record(!recording)));
        refresh.addEventListener('click', () => void load(api.debug.stanzas()));
        clear.  addEventListener('click', () => void load(api.debug.clear()));

        filter.addEventListener('input', draw);

        return store.onChange((event: StoreEvent) => { if (event.type === 'stanza') draw(); });

    }

};
