import { ChatRetentionSettingKeys } from "../../../services/auth";
import { NumericSettingField, ToggleSettingField } from "../controls";

/** The switch that deletes chats nobody has written in for a while, and how long that is. */
export default function ChatRetentionSettings() {
  return (
    <section className="settings-card">
      <div className="settings-card-header">
        <h3 className="settings-card-title">Chat history</h3>
      </div>
      <ToggleSettingField
        settingKey={ChatRetentionSettingKeys.AutoDeleteInactive}
        label="Delete inactive chats"
      >
        Deletes every user&apos;s chats with no new message for the days below, including ones
        already that old, within the hour. Starred chats are kept. Deleted chats can&apos;t be
        brought back.
      </ToggleSettingField>
      <NumericSettingField
        settingKey={ChatRetentionSettingKeys.AutoDeleteInactiveDays}
        label="Delete chats inactive for"
        min={1}
        max={3650}
        fallback={14}
        unit="days"
      >
        Set this before turning the switch on. Counted from the chat&apos;s newest message, or from
        its start if it has none.
      </NumericSettingField>
    </section>
  );
}
