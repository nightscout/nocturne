---
displayName: Sharing and history limits
standalone: true
---
The ways a person gives someone else access to their data, and what a client sees when access is limited.

## Ways to give access

| Method | For | Access |
| --- | --- | --- |
| Member invite | A caregiver or a clinician who needs lasting access. | A role in the tenant. Can include writes. |
| Guest link | Short-term access, such as a school day or a clinic visit. | Read-only, for 48 hours. |
| Public share link | Anyone who has the link. | Read-only, with no sign-in. |
| Connected app | A third-party app. | The scopes that the person approved through OAuth. |

No method can give more access than the person who gives it has.

## Public share link

A share link is a host name: `https://<token>.share.<base-domain>`. A request to that host needs no credential, and any credential it carries is ignored.

- The owner selects which categories the link shows. A new link shows glucose only.
- The link is read-only.
- The link shows the last 24 hours, unless the owner turns on full history.
- `POST /api/v4/share/rotate` replaces the token. The old link stops working. While the link is off, this call turns it on. Send `replace` to say which of the two you mean.
- `POST /api/v4/share/rotate?replace=true` only replaces a link that is on. While the link is off, the answer is `409` with the code `share_link_off`, and the link stays off. `replace` is read from the query only, not from a request body.
- `POST /api/v4/share/rotate?replace=false` only turns on a link that is off. While the link is on, the answer is `409` with the code `share_link_on`, and the link that is on keeps working.
- `POST /api/v4/share/rotate?replace=true&linkCreatedAt=<time>` only replaces the link that was made at that time. Send the `linkCreatedAt` that you read. Without `replace`, a call with `linkCreatedAt` also only replaces. While another link is on, the answer is `409` with the code `share_link_replaced`, and the link that is on keeps working.
- `linkCreatedAt` is the time when the link was made. It is null while the link is off. If it is not the time of a link that you keep, that link was replaced and no longer works.
- `DELETE /api/v4/share` turns the link off. While it is off, `fullHistory` is false. If you turn it on again, the new link does not keep the categories or the full history of the old link.
- `PUT /api/v4/share/scopes/{scope}` with `{"shared": true}` or `{"shared": false}` turns one category on or off. `{scope}` is one of the `shareableScopes` that `GET /api/v4/share` lists. The other categories stay as they are stored, so a change that someone made after your last read is kept. Use it for a switch.
- `PUT /api/v4/share/scopes` replaces the whole list of categories. A category that is not in your list is turned off.
- These calls and `PUT /api/v4/share/full-history` change a link that is on. While the link is off, the answer is `409` with the code `share_link_off`, and nothing is stored. `PATCH /api/v4/member-invites/members/{id}`, and the calls for the roles, the permissions and the 24-hour limit of a member, give the same answer for the Public member.
- A person can only share the categories that they can read. If the link shares another category, they cannot show the link, replace it or turn on full history. A change to the categories must leave only categories that the person can read. To take away more than one category that they cannot read, send the whole list. `GET /api/v4/share` lists the categories that they cannot share in `callerMayNotShareScopes`.

## Guest link

A guest link is a short code, valid for 48 hours. The guest enters the code in the web app, which calls `POST /api/v4/guest-links/activate` and receives a session cookie. A person can have five guest links at a time. A code that is not used yet counts.

## The 24-hour limit

A member, an API token, an OAuth grant, a guest link and a share link can each be limited to the last 24 hours of data. An owner, and a member who can change the tenant settings, cannot be limited as a member.

For a limited reader:

- A read returns only the records of the last 24 hours. Older records are absent, not refused: a list is shorter, and an older record is not found by its id.
- A state that started earlier and is still in effect, such as the active profile or a pump mode, is still returned to a member or a token. A share link never shows pump modes, overrides, profile switches or sleep.
- Statistics and reports cover only what the reader can see.
- A limited reader can create a record with any time. It cannot change, delete or restore a record older than 24 hours: the record is not found. A create that names such a record by its key, and would move it into the last 24 hours, is refused.
- When a limited credential moves or deletes a state, an older state that it had ended can be in effect again. A limited reader then gets the older state without its `source`.

The limit is applied in the database, so it is the same for every read, including the legacy Nightscout API.

A limited reader cannot create access that is wider than its own. An API token, an invite or a guest link that it creates has the same limit.

## Check what a credential can do

`GET /api/v4/me/permissions` returns the permissions of the current request in this tenant.
