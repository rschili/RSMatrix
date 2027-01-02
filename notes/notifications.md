# Mentions and replies

Desktop keeps room badges for unread counts and marks personal messages in the timeline even after reading. We chose to skip a separate queue of missed messages: walking notifications one by one felt less useful than the badges.

Matrix [lists notifications](https://spec.matrix.org/v1.20/client-server-api/#get_matrixclientv3notifications) across an account. `only=highlight` filters by push rule outcome. Each result includes the event, room ID and `read` flag. Clients paginate and filter by room and read state themselves. [Read receipts](https://spec.matrix.org/v1.20/client-server-api/#marking-notifications-as-read) clear notifications through a position in the room or thread. Jumping past a message can clear it even if it never appeared on screen. A walk through missed messages would need to keep its targets as receipts advance.

The personal cue uses the decrypted message directly. Check [mentions](https://spec.matrix.org/v1.20/client-server-api/#user-and-room-mentions) for the account’s user ID and [replies](https://spec.matrix.org/v1.20/client-server-api/#mentioning-the-replied-to-user) for a target sent by that account. Mentioning the original sender is optional. Exclude thread fallback relations (`is_falling_back`). The server can’t see encrypted mentions, and its highlights can include room-wide mentions, so the two sets can differ.
