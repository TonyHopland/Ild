import { EventLogEntry } from "../../types";
import "./NodeTimeline.css";

const eventTypeColors: Record<string, string> = {
  NodeStarted: "var(--info-text)",
  NodeCompleted: "var(--success-text)",
  NodeFailed: "var(--danger-text)",
  EdgeTraversed: "var(--violet-text)",
  LoopRunStarted: "var(--info-text)",
  LoopRunCompleted: "var(--success-text)",
  LoopRunFailed: "var(--danger-text)",
  LoopRunCancelled: "var(--text-3)",
  HumanFeedbackRequested: "var(--attention-text)",
  HumanFeedbackReceived: "var(--success-text)",
  RecoveryTriggered: "var(--attention-text)",
  VariableSet: "var(--chart-cost)",
  NodeRetrying: "var(--attention-text)",
  ResumeFellBackToRetry: "var(--attention-text)",
  Error: "var(--danger-text)",
};

interface NodeEventsSectionProps {
  events: EventLogEntry[];
}

export default function NodeEventsSection({ events }: NodeEventsSectionProps) {
  if (events.length === 0) return <div className="node-events-empty">No events</div>;

  return (
    <div className="node-events-list">
      {events.map((event) => {
        const color = eventTypeColors[event.eventType] ?? "var(--text-3)";
        return <EventItem key={event.id} event={event} color={color} />;
      })}
    </div>
  );
}

interface EventItemProps {
  event: EventLogEntry;
  color: string;
}

function EventItem({ event, color }: EventItemProps) {
  return (
    <div className="node-event-item">
      <span className="node-event-badge" style={{ borderColor: color, color }}>
        {event.eventType}
      </span>
      <span className="node-event-message">{event.payload}</span>
      <time className="node-event-time" dateTime={event.timestamp}>
        {new Date(event.timestamp).toLocaleString()}
      </time>
    </div>
  );
}
