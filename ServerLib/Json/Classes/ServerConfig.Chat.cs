using Newtonsoft.Json;

namespace ServerLib.Json
{
    // 0.5.0 (2026-12-01): chat settings (Controllers/DialogueController.cs). All optional in server.json.
    public partial class ServerConfig
    {
        public partial class Base
        {
            /// <summary>On quest Success the trader sends the reward items as a chat message with attachments (Exp and
            /// standing are still applied at once). Off: items go straight into the stash as before.</summary>
            [JsonProperty("questRewardsByMail")]
            public bool QuestRewardsByMail { get; set; } = true;

            [JsonProperty("chat")]
            public ChatConfig Chat { get; set; } = new();

            public class ChatConfig
            {
                /// <summary>Chat routes answer at all (off: dialog list empty, sending refused; quest mail still works).</summary>
                [JsonProperty("enabled")]
                public bool Enabled { get; set; } = true;

                /// <summary>The global chat room of this server.</summary>
                [JsonProperty("globalChat")]
                public bool GlobalChat { get; set; } = true;

                /// <summary>Longest message in characters.</summary>
                [JsonProperty("maxLength")]
                public int MaxLength { get; set; } = 300;

                /// <summary>Minimum seconds between two messages of one player (any chat).</summary>
                [JsonProperty("minSecondsBetweenMessages")]
                public double MinSecondsBetweenMessages { get; set; } = 1.0;

                /// <summary>Messages kept for the global / staff rooms.</summary>
                [JsonProperty("roomHistory")]
                public int RoomHistory { get; set; } = 200;

                /// <summary>Messages kept per private dialogue and group chat (oldest dropped; messages with uncollected
                /// items are kept).</summary>
                [JsonProperty("dialogueHistory")]
                public int DialogueHistory { get; set; } = 300;

                /// <summary>Global chat slow mode at start (seconds between messages per player; moderators: /slowmode).</summary>
                [JsonProperty("slowmodeSeconds")]
                public int SlowmodeSeconds { get; set; } = 0;

                /// <summary>Players can send items from their stash in private dialogues.</summary>
                [JsonProperty("sendItems")]
                public bool SendItems { get; set; } = true;

                /// <summary>Most items (with their contents) per message.</summary>
                [JsonProperty("sendItemsMax")]
                public int SendItemsMax { get; set; } = 10;

                /// <summary>Seconds between two item sends of one player.</summary>
                [JsonProperty("sendItemsCooldownSeconds")]
                public int SendItemsCooldownSeconds { get; set; } = 30;

                /// <summary>Most members of a group chat (owner included).</summary>
                [JsonProperty("groupMaxMembers")]
                public int GroupMaxMembers { get; set; } = 20;

                /// <summary>Most friends per player.</summary>
                [JsonProperty("maxFriends")]
                public int MaxFriends { get; set; } = 100;

                /// <summary>0.5.0 (2026-12-01): hours attached items (quest rewards, sent items) can be collected; after
                /// that they are gone. 0 = no limit.</summary>
                [JsonProperty("attachmentHours")]
                public int AttachmentHours { get; set; } = 72;
            }
        }
    }
}
