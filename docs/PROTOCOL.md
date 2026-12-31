# Ferry protocol, version 1

Both apps implement this page. Change it here first, then in
`windows/Ferry.Core/Wire` and `ios/Ferry/Net`.

## Who connects to whom

The iPhone app listens on TCP port **47811**. The PC always dials out, so Windows
needs no firewall rule.

| Path  | How the PC reaches the phone |
|-------|------------------------------|
| Cable | Apple Mobile Device Service (`127.0.0.1:27015`, usbmux) tunnels to the port |
| Wi-Fi | Directly, at an address found with Bonjour (`_ferrylink._tcp`, TXT `id`, `name`) or reported by the phone last time |

The cable is always tried first. Every file read or write can start at an offset, so
a transfer that loses one path carries on over the other.

## Frames

`u32 length (big-endian)` + `body`, at most 4 MiB. During the handshake the body is
plain JSON. Byte fields in JSON are base64.

After the handshake the body is AES-256-GCM: ciphertext followed by a 16-byte tag.
Nonce = 4 zero bytes + `u64` big-endian frame counter, one counter and one key per
direction. The 4 length bytes are the additional authenticated data. The plaintext is
one kind byte plus the payload:

| Kind | Payload |
|------|---------|
| 1 JSON | a request, a reply or an event |
| 2 Data | file bytes, at most 256 KiB |
| 3 End  | `i64` big-endian: total size of the whole file |

## Handshake

Keys are P-256, sent as 65-byte X9.63 points; nonces are 32 bytes. `Z` is the raw ECDH
secret (the X coordinate).

    transcript = SHA256("ferry/1" | mode | len16(x) x ... )
                 for x in pcId, phoneId, pcPub, pcNonce, phonePub, phoneNonce
                 mode: byte 0 = pair, 1 = resume
    session    = HKDF-SHA256(ikm Z, salt pairKey, info "ferry/1 session" | transcript, 96 bytes)
               = pc-to-phone key (32) | phone-to-pc key (32) | confirm key (32)
    phoneMac   = HMAC-SHA256(confirm key, "phone")
    pcMac      = HMAC-SHA256(confirm key, "pc")

**Pairing**, once per PC:

1. PC: `{type:"hello", v:1, mode:"pair", id, name, commit}`, commit = `SHA256("ferry/1 commit" | pcPub | pcNonce)`
2. Phone: `{type:"hello", id, name, pub, nonce}`
3. PC: `{type:"reveal", pub, nonce}`. The phone checks the commitment.
4. Both screens show `u32(SHA256("ferry/1 code" | transcript)[0..4]) mod 1000000`.
5. Phone, after the person taps Allow: `{type:"allow", mac: phoneMac}`, otherwise `{type:"deny"}`
6. PC: `{type:"auth", mac: pcMac}`. Over Wi-Fi the person confirms the code on the PC first.

Both store `pairKey = HKDF-SHA256(ikm Z, salt transcript, info "ferry/1 pair", 32 bytes)`.
The commitment stops someone in the middle from steering both screens to one code.

**Resuming**, every later connection:

1. PC: `{type:"hello", v:1, mode:"resume", id, name, pub, nonce}`
2. Phone: `{type:"hello", id, name, pub, nonce, mac: phoneMac}`, or `{type:"unpaired", id}`
3. PC: `{type:"auth", mac: pcMac}`

## Requests

One request at a time per connection; the PC opens several connections to work in
parallel. A failure is `{ok:false, code, error}` where `error` is fit to show a person.

| Request | Reply |
|---------|-------|
| `{op:"info"}` | `{name, model, system, battery, charging, freeBytes, totalBytes, photoAccess, addresses, appVersion}` |
| `{op:"photos", offset, limit}` | `{total, items:[{id, kind:"photo"/"video"/"live", taken, width, height, seconds}]}`, newest first |
| `{op:"thumb", id, px}` | one Data frame holding a JPEG |
| `{op:"files", path}` | `{items:[{name, folder, size, modified}]}` inside the app's own folder |
| `{op:"open", from:"photo", id, part:"main"/"motion", jpeg}` | `{name, size, created, modified}`; size -1 when unknown |
| `{op:"open", from:"file", path}` or `{op:"open", from:"outbox", id}` | the same |
| `{op:"read", offset}` | Data frames of the opened item, then End |
| `{op:"write", upload, name, path, size, modified, photos}` | `{offset}` to start from. The PC sends Data frames and End, the phone answers `{savedTo:"photos"/"files", name}` |
| `{op:"done", id}` | `{ok:true}`: an outbox item arrived safely |
| `{op:"events"}` | turns the connection into the event stream |

`photoAccess` is `full`, `limited`, `denied` or `ask`. Times are Unix seconds.

**Events.** The phone sends `{event:"ping", battery, charging}` every 2 seconds,
`{event:"outbox", items:[{id, name, size}]}` with everything waiting to go to the PC, and
`{event:"photos"}` or `{event:"files"}` when those change. The PC sends
`{op:"ping", activity}` every 2 seconds, or 4 times as often while it copies; `activity` is
null or `{toPhone, progress, item, items, speed}` for its whole queue. Either side treats 8 silent seconds as a lost link.
