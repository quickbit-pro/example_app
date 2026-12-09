# Customer file rebuild

Every PDF, JPG or PNG a customer uploads is replaced by a copy the server made before anyone else
receives it: the file is drawn to plain pixels, and the API writes a new JPEG (or an image-only
PDF) from those pixels. Scripts, attachments, hidden data and malformed structures are not carried
over, whether or not the attack is known. It is not a virus scanner and needs no signature updates.

Parsing the customer's bytes is the risky step, so it happens in a separate helper
(`rebuild.sh`, which runs poppler's `pdftoppm`) that systemd starts fresh for each file with no
network, no access to application files, a throwaway user and memory and time limits. The API does
not trust the helper's output either: it accepts raw pixel pages of the size it asked for and nothing else.

## Install on a server (once, as root)

    apt-get install -y poppler-utils
    groupadd --system upload-rebuild
    install -D -m 0755 rebuild.sh /usr/local/lib/upload-rebuild/rebuild.sh
    install -m 0644 upload-rebuild.socket 'upload-rebuild@.service' /etc/systemd/system/
    systemctl daemon-reload
    systemctl enable --now upload-rebuild.socket

Each API's service user must be in the `upload-rebuild` group, for example
`usermod -aG upload-rebuild cardeo`, then restart that API.

## Turn it on in an API

In that deployment's appsettings:

    "UploadRebuild": { "Socket": "/run/upload-rebuild.sock" }

With `Socket` empty, files are checked but not rebuilt and the API logs a warning at start. Once it
is set the API fails closed: if the helper is down or cannot draw a file, the upload is refused.

`Command` (the path of `rebuild.sh`) runs the helper directly with no sandbox. It is for
development machines only.

## What customers will notice

- Text in an uploaded PDF is no longer selectable, and digital signatures on it are gone.
- PNG uploads are stored and forwarded as JPG.
- PDFs over 30 pages and password-protected PDFs are refused with a message saying why.

## Check it works

    journalctl -t upload-rebuild -n 20
    systemd-analyze security 'upload-rebuild@.service'
