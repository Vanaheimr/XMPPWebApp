import { config } from '../config';

export type Presence         = 'offline' | 'available' | 'away' | 'chat' | 'dnd' | 'xa';
export type Subscription     = 'none' | 'to' | 'from' | 'both' | 'remove';
export type ChatState        = 'active' | 'composing' | 'paused' | 'inactive' | 'gone';
export type ConnectionState  = 'unconfigured' | 'disconnected' | 'connecting' | 'connected' | 'reconnecting';
export type ContactAction    = 'add' | 'accept' | 'deny' | 'remove';
export type SaslMechanism    = 'SCRAM-SHA-256' | 'SCRAM-SHA-1' | 'PLAIN';
export type AccountSource     = 'none' | 'file' | 'arguments';

/** The SASL mechanisms the account page offers, strongest first. */
export const saslMechanisms: SaslMechanism[] = ['SCRAM-SHA-256', 'SCRAM-SHA-1', 'PLAIN'];

/** The XMPP account settings, as the account page reads them - never the password. */
export interface AccountInfo {
    jid:                string;
    websocket:          string | null;
    minimumSasl:        SaslMechanism;
    allowInsecure:      boolean;
    trustAnnouncement:  boolean;
    /** whether a password is stored; the page never receives the password itself */
    passwordSet:        boolean;
    /**
     * XEP-0084: the id of the picture this account last published, or null.
     *
     * Not a setting and not in the account file: it is what the server holds,
     * and pointing this app at a different server would make it somebody
     * else's question.
     */
    avatar:             string | null;
}

/** What the account page sends: the same fields, and a password only when changing it. */
export interface AccountUpdate {
    jid:                string;
    password?:          string;
    websocket:          string | null;
    minimumSasl:        SaslMechanism;
    allowInsecure:      boolean;
    trustAnnouncement:  boolean;
}

/** The answer of every account route. */
export interface AccountResponse {
    configured:   boolean;
    source:       AccountSource;
    account:      AccountInfo | null;
    connection:   Connection;
}

/** One registered passkey, as the account routes list it. */
export interface Passkey {
    id:          string;
    name:        string;
    createdAt:   string;
    lastUsedAt:  string | null;
}

/** The options of one ceremony, with every byte string as base64url. */
export interface PasskeyCeremony {
    ceremonyId:  string;
    publicKey:   Record<string, unknown>;
}

/**
 * Proof that whoever is asking is still at the keyboard, for the two account
 * routes that cannot be undone by closing the tab. Either the password of this
 * page's account - not the XMPP one - or a passkey assertion.
 */
export type Confirmation = { password: string }
                         | { ceremonyId: string; credential: unknown };

/** What the settings page sends to change the password of the account. */
export interface PasswordUpdate {
    /** required: a session alone must not be able to take the account over */
    currentPassword:  string;
    newPassword:      string;
}

/**
 * A file that was shared in a conversation and has been fetched into the
 * archive beside it. The URL is not part of this - `mediaURL` builds it from
 * the conversation and the name, so that what lies on disk carries no address
 * of this web app.
 */
export interface Media {
    name:         string;
    contentType:  string;
    size:         number;
    /** where it came from, for the link to the original */
    source:       string | null;
}

/**
 * How the sending device's OMEMO identity key stood when a message arrived.
 *
 * Only two of the three can ride on a message. 'new' is the ordinary case and
 * not a warning: blind trust means the first message from a device is read
 * without anybody having compared a fingerprint. 'changed' is the one that
 * matters - the same device, a different key - and it never appears here,
 * because such a message is refused and there is no line to mark. It arrives as
 * a notice instead, with both fingerprints in it.
 */
export type Identity = 'new' | 'known' | 'changed';

/** One line of a conversation. The body is plain text: the page escapes it. */
export interface Message {
    id:         string;
    chat:       string;
    direction:  'in' | 'out';
    from:       string;
    body:       string;
    timestamp:  string;
    delayed:    boolean;
    carbon:     boolean;
    corrects:   string | null;
    /** XEP-0461: the id of the message this one answers */
    repliesTo:  string | null;
    /**
     * The quoted lines an answer came with, taken out of the body.
     *
     * An answer carries the text it answers a second time, as "> " lines, for
     * clients that cannot follow the reference. This one can, so the duplicate
     * is kept here rather than in the body - but kept, because it is sometimes
     * the only copy of what is being answered.
     */
    quote:      string | null;
    /**
     * XEP-0424: the sender took this line back.
     *
     * The line keeps its place and has lost its text. Removing it outright
     * would reshuffle the conversation under whoever is reading it; keeping
     * the words would defeat the request.
     */
    retracted:  boolean;
    corrected:  boolean;
    delivered:  boolean;
    displayed:  boolean;
    /** XEP-0384: whether this line travelled encrypted */
    encrypted:  boolean;
    /** how the sending device's key stood; null for a line that came in the clear */
    identity:   Identity | null;
    /** whether it was the older OMEMO: then what it answers or corrects was not encrypted */
    legacyOmemo: boolean;
    /** the file this message handed over, once it has been fetched */
    media:      Media | null;
}

/** XEP-0384: what came of setting up encryption with a contact again. */
export interface EncryptionRenewed {
    /** with how many of their devices there is a new session */
    renewed:  number;
    /** the devices whose session stays as it was, and why */
    skipped:  { device: number; reason: string }[];
}

/**
 * XEP-0384: what this side can do with encryption.
 *
 * Reading and writing are different capabilities: this app can encrypt before
 * anybody has heard of its device, and nobody writes to it encrypted until they
 * have. Neither says whether a *particular* message will be encrypted: that
 * depends on the devices at the far end and on the switch for that
 * conversation, and every line says for itself.
 */
export interface Omemo {
    /** whether OMEMO is configured at all (--no-omemo turns it off) */
    configured:   boolean;
    /** whether this device is announced and can read encrypted messages */
    receiving:    boolean;
    /** whether this app encrypts what it sends - false, and it says so */
    sending:      boolean;
    /** whether the older OMEMO is spoken as well (--legacy-omemo turns it on) */
    legacy:       boolean;
    /** whether this device is announced in that one, too */
    legacyReceiving: boolean;
    deviceId:     number | null;
    /** this device's own fingerprint, for somebody to compare */
    fingerprint:  string | null;
}

/** A conversation as the list shows it. */
export interface Chat {
    jid:             string;
    name:            string | null;
    displayName:     string;
    inRoster:        boolean;
    subscription:    Subscription;
    pendingRequest:  boolean;
    presence:        Presence;
    status:          string | null;
    chatState:       ChatState | null;
    unread:          number;
    lastMessage:     Message | null;
    lastActivity:    string | null;
    /**
     * XEP-0384: 'auto' encrypts whenever the far end can read it, 'off' is
     * somebody having said not to for this conversation.
     *
     * There is no 'on': this app encrypts when it can and writes in the clear
     * when it cannot, and every line says which of the two it was.
     */
    encryption:      'auto' | 'off' | 'unsupported';
    /**
     * XEP-0084: the id of this contact's picture, or null when they have none
     * this app kept.
     *
     * The id is the SHA-1 of the bytes, which is why it is the id and not an
     * address: it changes exactly when the face does, so `avatarURL` builds an
     * address that can be cached forever and is never stale.
     */
    avatar:          string | null;
}

/** XEP-0045: where a room stands from this app's side. */
export type RoomState = 'joining' | 'joined' | 'refused' | 'left';

/** Somebody in a room. */
export interface Occupant {
    nick:         string;
    affiliation:  'outcast' | 'none' | 'member' | 'admin' | 'owner';
    role:         'none' | 'visitor' | 'participant' | 'moderator';
    /**
     * Their real address, or null — **null is the normal case.** A room is
     * semi-anonymous unless configured otherwise, and then only its moderators
     * are told who anybody is. It is also exactly what decides whether the room
     * can be encrypted in.
     */
    jid:          string | null;
    self:         boolean;
}

/** One line said in a room. */
export interface RoomMessage {
    id:         string;
    room:       string;
    /** Who said it — their name in the room, which is all everybody present shares. */
    nick:       string;
    mine:       boolean;
    body:       string;
    timestamp:  string;
    /** Held on the way, or out of the room's history on entering. */
    delayed:    boolean;
    encrypted:  boolean;
    repliesTo:  string | null;
    quote:      string | null;
    /**
     * XEP-0045, section 7.5: said to this account alone, inside the room.
     *
     * Shown as a line in the room because that is where it was said, and marked
     * because **the composer answers the room**. This app can read a private
     * word and cannot yet send one, and an unmarked line would make that a trap.
     */
    private:    boolean;
    /** XEP-0308: whether this line has been replaced by a correction. */
    corrected:  boolean;
    /**
     * XEP-0424: the sender took this line back.
     *
     * The line keeps its place and has lost its text. Removing it outright
     * would reshuffle the conversation under whoever is reading it; keeping
     * the words would defeat the request.
     */
    retracted:  boolean;
    /**
     * XEP-0359: the name the room gave this line, or null while it has none.
     *
     * What an answer here points at (and `repliesTo` of an answer names), and
     * never the `id`: that is the sender's, and everybody present may see a
     * different one. A line of ours learns it from its reflection, a moment
     * after it was said - and in a room that names nothing, never.
     */
    stanzaId:   string | null;
}

/** A room as the list in the room view shows it. */
export interface Room {
    jid:            string;
    displayName:    string;
    /** What this app is called in there. */
    nick:           string;
    state:          RoomState;
    subject:        string | null;
    subjectBy:      string | null;
    nonAnonymous:   boolean;
    /** Whether this app may configure it. */
    owner:          boolean;
    /**
     * Why nothing in this room can be encrypted, or null when it can.
     *
     * The reason and not a boolean: a lock that is greyed out and says nothing
     * tells somebody encryption is impossible, when it is usually one setting
     * away.
     */
    cannotEncrypt:  string | null;
    occupants:      Occupant[];
    unread:         number;
    lastMessage:    RoomMessage | null;
    lastActivity:   string | null;
    /** Why the service would not let us in, or null. */
    refusal:        string | null;
}

export interface RoomList {
    seq:    number;
    rooms:  Room[];
}

export interface RoomMessages {
    seq:       number;
    room:      Room;
    messages:  RoomMessage[];
}

/** What a search in one conversation found. */
export interface ChatSearch {
    seq:       number;
    query:     string;
    messages:  Message[];
    /** true when the archive stopped at the limit and there are older matches */
    hasMore:   boolean;
}

/** One stanza as it went over the wire. */
export interface Stanza {
    seq:        number;
    timestamp:  string;
    direction:  'in' | 'out';
    xml:        string;
}

/** The debug trace: the last stanzas, and whether more than that is recorded. */
export interface StanzaTrace {
    /** whether it is recording: keeping more, and sending each one as it passes */
    enabled:            boolean;
    /** how many stanzas are kept before the oldest one goes */
    capacity:           number;
    /** how many it would be while recording */
    recordingCapacity:  number;
    seq:                number;
    stanzas:            Stanza[];
}

/** The XMPP connection of the web app. */
export interface Connection {
    state:             ConnectionState;
    jid:               string;
    fullJid:           string | null;
    websocket:         string | null;
    carbons:           boolean;
    streamManagement:  boolean;
    /** absent while no account is configured */
    omemo?:            Omemo;
    connectedAt:       string | null;
    error:             string | null;
    /** when it is tried again by itself; null while connected, or when a refused login ended it */
    nextAttemptAt?:    string | null;
}

export interface Status {
    service:     string;
    version:     string;
    hermod:      string | null;
    ratatoskr:   string | null;
    timestamp:   string;
    uptime:      string;
    connection:  Connection;
    contacts:    number;
    chats:       number;
    unread:      number;
    sessions:    number;
    seq:         number;
}

/** Who is signed in to the web page. */
/** The signed-in account, as HTTPExtAPI answers it. */
export interface Me {
    user:     { id: string; name?: string; passkeys?: number };
    session:  { createdAt: string; expiresAt: string } | null;
}

export interface ChatList {
    seq:    number;
    chats:  Chat[];
}

export interface ChatMessages {
    seq:       number;
    chat:      Chat;
    messages:  Message[];
    /** whether the archive holds anything from before the oldest message here */
    hasMore:   boolean;
}

/** What a scroll into the past brings back: older messages, straight from the archive. */
export interface OlderMessages {
    seq:       number;
    before:    string;
    messages:  Message[];
    hasMore:   boolean;
}


export class ApiError extends Error {

    constructor(public readonly status:  number,
                message:                 string,
                public readonly body?:   unknown) {
        super(message);
        this.name = 'ApiError';
    }

    get isUnauthorized(): boolean {
        return this.status === 401;
    }

}


let unauthorizedHandler: (() => void) | null = null;

/** Called whenever the API answers 401, i.e. the session is gone. */
export function onUnauthorized(handler: () => void): void {
    unauthorizedHandler = handler;
}


async function request<T>(method: string, path: string, body?: unknown, base: string = config.apiBase): Promise<T> {

    const headers: Record<string, string> = { 'Accept': 'application/json' };

    if (body !== undefined)
        headers['Content-Type'] = 'application/json';

    // Same origin, so the session cookie travels with every request.
    const response = await fetch(base + path, {
                               method,
                               headers,
                               credentials: 'same-origin',
                               body: body !== undefined ? JSON.stringify(body) : undefined
                           });

    if (response.status === 401)
        unauthorizedHandler?.();

    if (response.status === 204) {
        // Nothing to read, but reading it lets the browser finish the request
        // cleanly instead of aborting an unconsumed body.
        await response.arrayBuffer();
        return undefined as T;
    }

    const text = await response.text();
    let json: unknown = null;

    try {
        json = text.length > 0 ? JSON.parse(text) : null;
    }
    catch {
        if (response.ok)
            throw new ApiError(response.status, `Invalid JSON in the response of ${method} ${path}`, text);
    }

    if (!response.ok) {

        const message = typeof json === 'object' && json !== null && 'error' in json && typeof json.error === 'string'
                            ? json.error
                            : `${response.status} ${response.statusText}`;

        throw new ApiError(response.status, message, json);

    }

    return json as T;

}


const jid = (value: string) => encodeURIComponent(value);


/**
 * Posts raw bytes and reads the JSON answer.
 *
 * Apart from `request` because the two differ in exactly the thing `request`
 * takes for granted: there is no JSON to stringify, and the Content-Type is the
 * file's rather than application/json. Folding that into `request` would mean a
 * branch in the one function every other call goes through.
 */
async function sendBytes<T>(path: string, file: File, method: string = 'POST'): Promise<T> {

    const response = await fetch(config.apiBase + path, {
                               method,
                               // Whatever the browser made of the file, or
                               // nothing: the server does not believe it either
                               // way - it works the type out from the name, and
                               // an upload service is told octet-stream when the
                               // file is encrypted.
                               headers:      { 'Accept': 'application/json',
                                               'Content-Type': file.type.length > 0 ? file.type : 'application/octet-stream' },
                               credentials:  'same-origin',
                               body:         file
                           });

    if (response.status === 401)
        unauthorizedHandler?.();

    const text = await response.text();
    let json: unknown = null;

    try {
        json = text.length > 0 ? JSON.parse(text) : null;
    }
    catch {
        if (response.ok)
            throw new ApiError(response.status, `Invalid JSON in the response of ${method} ${path}`, text);
    }

    if (!response.ok) {

        const message = typeof json === 'object' && json !== null && 'error' in json && typeof json.error === 'string'
                            ? json.error
                            : `${response.status} ${response.statusText}`;

        throw new ApiError(response.status, message, json);

    }

    return json as T;

}

export const api = {

    /** The Server-Sent Events stream; the browser sends the session cookie along. */
    eventsURL:  `${config.apiBase}/events`,

    auth: {
        me:              ()                                  => request<Me>  ('GET',  '/auth/me',       undefined,                     config.authBase),
        // "login" and not "username": HTTPExtAPI takes the e-mail address just
        // as well, so the field is named after what it is for.
        login:           (login: string, password: string)   => request<Me>  ('POST', '/auth/login',    { login, password },           config.authBase),
        logout:          ()                                  => request<void>('POST', '/auth/logout',   undefined,                     config.authBase),
        rename:          (displayName: string)               => request<Me>  ('PUT',  '/auth/me',       { displayName },               config.authBase),
        changePassword:  (update: PasswordUpdate)            => request<void>('POST', '/auth/password', update,                        config.authBase)
    },

    /**
     * The passkey ceremonies. These routes exist only when the server could
     * name an origin a browser will accept, so a 404 here is an answer and not
     * a fault - see passkeys.ts.
     */
    passkeys: {
        list:             ()                       => request<{ passkeys: Passkey[] }>('GET',    '/auth/passkeys',                 undefined, config.authBase),
        registerOptions:  ()                       => request<PasskeyCeremony>        ('POST',   '/auth/passkeys/register/options', {},       config.authBase),
        register:         (body: unknown)          => request<{ passkey: Passkey }>   ('POST',   '/auth/passkeys/register',         body,     config.authBase),
        loginOptions:     (login?: string)         => request<PasskeyCeremony>        ('POST',   '/auth/passkeys/login/options',    login !== undefined ? { login } : {}, config.authBase),
        login:            (body: unknown)          => request<Me>                     ('POST',   '/auth/passkeys/login',            body,     config.authBase),
        rename:           (id: string, name: string) => request<{ passkey: Passkey }> ('PUT',    `/auth/passkeys/${encodeURIComponent(id)}`, { name }, config.authBase),
        remove:           (id: string)             => request<void>                   ('DELETE', `/auth/passkeys/${encodeURIComponent(id)}`, undefined, config.authBase)
    },

    status:     ()  => request<Status>('GET',  '/status'),
    reconnect:  ()  => request<{ connection: Connection }>('POST', '/connection/reconnect'),

    account: {
        get:     ()                       => request<AccountResponse>('GET',    '/account'),
        save:    (account: AccountUpdate, confirm: Confirmation)  => request<AccountResponse>('PUT',    '/account', { ...account, confirm }),
        forget:  (confirm: Confirmation)                          => request<AccountResponse>('DELETE', '/account', { confirm }),

        /**
         * XEP-0084: publishes a picture, or takes the published one down.
         *
         * No confirmation, unlike saving the account or forgetting it: those
         * two point this program at a server or hand it a password, and this
         * one changes a picture that can be changed back. What it does do is
         * tell everybody subscribed, which is the whole point of it.
         */
        setAvatar:     (file: File) => sendBytes<{ avatar: string; type: string; bytes: number }>('/account/avatar', file, 'PUT'),
        removeAvatar:  ()           => request<{ avatar: null }>('DELETE', '/account/avatar')
    },

    /**
     * XEP-0084: where a face is served from.
     *
     * By the id, which is the SHA-1 of the bytes - so this address means one
     * particular picture for ever and the browser is told to keep it for ever.
     * Same origin, so the session cookie travels with it and no other host is
     * ever asked who is looking at whom.
     */
    avatarURL:  (id: string) => `${config.apiBase}/avatars/${encodeURIComponent(id)}`,



    /**
     * Where a file of a conversation is served from. Same origin, so the
     * session cookie travels with the picture - and the browser never asks the
     * host the file came from, which would tell it who is reading what.
     */
    mediaURL:  (chat: string, name: string) => `${config.apiBase}/chats/${jid(chat)}/media/${encodeURIComponent(name)}`,

    chats: {
        list:      ()                                        => request<ChatList>            ('GET',  '/chats'),
        open:      (chat: string)                            => request<{ seq: number; chat: Chat }>('POST', '/chats', { jid: chat }),
        messages:  (chat: string)                            => request<ChatMessages>        ('GET',  `/chats/${jid(chat)}/messages`),
        older:     (chat: string, before: string, limit?: number) => request<OlderMessages>(
                       'GET',
                       `/chats/${jid(chat)}/messages?before=${encodeURIComponent(before)}` +
                       (limit !== undefined ? `&limit=${limit}` : '')
                   ),
        /**
         * Sends a line; with `repliesTo`, as an answer to that one (XEP-0461).
         *
         * Only the id goes: the server looks the line up and quotes what it
         * said, not what the page claims it said.
         */
        send:      (chat: string, body: string, repliesTo?: string) => request<{ seq: number; message: Message }>('POST', `/chats/${jid(chat)}/messages`, { body, repliesTo }),
        /**
         * XEP-0308: replaces the last line sent here instead of saying a new one.
         *
         * A correction travels the way its line did: encrypted for a line that
         * went encrypted, and refused when nobody can read an encrypted one any
         * more - in the clear it would carry the text that was encrypted.
         */
        correct:   (chat: string, body: string)              => request<Message>('POST', `/chats/${jid(chat)}/messages`, { body, corrects: true }),
        /** XEP-0424: takes a line back. A request and not a deletion. */
        retract:   (chat: string, id: string)                => request<Message>('POST', `/chats/${jid(chat)}/messages`, { retracts: id }),

        /** How large a file sent here may be, in bytes; null when the upload service names no limit. */
        fileLimit: (chat: string)                            => request<{ maxSize: number | null }>('GET', `/chats/${jid(chat)}/files`),

        /**
         * Sends a file (XEP-0363, and XEP-0454 when the conversation is
         * encrypted - the server decides that, not this).
         *
         * The bytes go as the body and the name as a query parameter, rather
         * than as a multipart form: there is one file and one field, and
         * multipart would be a parser for a shape nothing here needs.
         */
        sendFile:  (chat: string, file: File)                => sendBytes<{ seq: number; message: Message }>(`/chats/${jid(chat)}/files?name=${encodeURIComponent(file.name)}`, file),
        read:      (chat: string)                            => request<void>                ('POST', `/chats/${jid(chat)}/read`),

        /**
         * The lines of this conversation containing the text, newest first.
         *
         * Answered from the archive, so it reaches the whole conversation and
         * not only what the page has loaded — and it changes nothing, the
         * unread count included: searching is not reading.
         */
        search:    (chat: string, query: string)             => request<ChatSearch>('GET', `/chats/${jid(chat)}/search?q=${encodeURIComponent(query)}`),
        state:     (chat: string, state: ChatState)          => request<void>                ('POST', `/chats/${jid(chat)}/state`, { state }),
        contact:   (chat: string, action: ContactAction)     => request<void>                ('POST', `/chats/${jid(chat)}/contact`, { action }),

        /** XEP-0384: turn encryption off for this conversation, or back on. */
        encryption: (chat: string, enabled: boolean)         => request<{ seq: number; encryption: 'auto' | 'off' | 'unsupported' }>('POST', `/chats/${jid(chat)}/encryption`, { enabled }),

        /**
         * XEP-0384: begins the encrypted sessions with this contact anew.
         *
         * **Only because somebody pressed something**, never in answer to a
         * message that could not be read: section 8 forbids that.
         */
        renewEncryption: (chat: string)                      => request<EncryptionRenewed>('POST', `/chats/${jid(chat)}/encryption/renew`)
    },

    /**
     * XEP-0045. A branch of its own, because rooms are a view of their own:
     * nothing under `/rooms` is a conversation and nothing under `/chats` is a
     * room.
     */
    rooms: {
        list:      ()                                => request<RoomList>    ('GET',    '/rooms'),
        join:      (room: string, nick?: string)     => request<{ seq: number; room: Room }>('POST', '/rooms', { jid: room, nick }),
        leave:     (room: string)                    => request<void>        ('DELETE', `/rooms/${jid(room)}`),
        messages:  (room: string)                    => request<RoomMessages>('GET',    `/rooms/${jid(room)}/messages`),

        /**
         * Says something. Encrypted when the room can carry it and in the clear
         * when it cannot — the server decides that, not this, and the line that
         * comes back says which of the two it was.
         */
        /** Says something in the room; with `repliesTo` (a line's id), as an answer to that line. */
        send:      (room: string, body: string, repliesTo?: string) => request<{ message: RoomMessage }>('POST', `/rooms/${jid(room)}/messages`, { body, repliesTo }),
        /** XEP-0308: replaces the last line this app said in the room. */
        correct:   (room: string, body: string)      => request<RoomMessage>('POST', `/rooms/${jid(room)}/messages`, { body, corrects: true }),
        /** XEP-0424: takes a line back, by the name the room gave it. */
        retract:   (room: string, id: string)        => request<RoomMessage>('POST', `/rooms/${jid(room)}/messages`, { retracts: id }),
        read:      (room: string)                    => request<void>        ('POST',   `/rooms/${jid(room)}/read`),
        subject:   (room: string, subject: string)   => request<void>        ('POST',   `/rooms/${jid(room)}/subject`, { subject }),

        /**
         * Makes the room one that can be written in encrypted (section 10.2.1).
         *
         * **It changes the room for everybody in it** — from then on every
         * occupant can see who every other occupant really is. Ask before
         * calling it.
         */
        openUp:    (room: string)                    => request<{ seq: number; room: Room }>('POST', `/rooms/${jid(room)}/encryption`)
    },

    /**
     * XML debug: what went over the wire.
     *
     * The last ones are there at any time; `record` keeps more of them and
     * sends each one down the event stream. The SASL exchange is emptied out
     * before anything is stored, so this never shows a credential.
     */
    debug: {
        stanzas:  ()                  => request<StanzaTrace>('GET',  '/debug/stanzas'),
        record:   (enabled: boolean)  => request<StanzaTrace>('POST', '/debug/stanzas', { enabled }),
        clear:    ()                  => request<StanzaTrace>('POST', '/debug/stanzas', { clear: true })
    }

};
