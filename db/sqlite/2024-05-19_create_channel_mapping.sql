CREATE TABLE ValorantChannelMapping (
    val_puuid TEXT NOT NULL,
    disc_channel_id ULONG NOT NULL,
    PRIMARY KEY (val_puuid, disc_channel_id)
);

-- Substitute <default-channel-id> with the target Discord channel id (owner-only values live in docs/hosting.local.md).
INSERT INTO ValorantChannelMapping (val_puuid, disc_channel_id)
SELECT val_puuid, <default-channel-id>
FROM ValorantUsers;
