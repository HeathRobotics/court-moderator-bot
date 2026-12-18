export interface PortalMessage {
  id: string;
  direction: "sent" | "received";
  at: string;
  text: string;
  deliveredText: string | null;
  aiVersion: boolean;
  status: string;
  autoAnswer?: string | null;
  autoAnswerSource?: string | null;
}

export function formatAt(at: string): string {
  const d = new Date(at);
  return Number.isNaN(d.getTime()) ? at : d.toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" });
}

export function MessageList({ messages, otherName }: { messages: PortalMessage[]; otherName: string }) {
  if (messages.length === 0) return <p className="hint">No messages yet.</p>;
  return (
    <ul className="messages" aria-label="Messages">
      {messages.map((m) => {
        const sent = m.direction === "sent";
        const who = sent ? "You" : otherName;
        return (
          <li key={m.id} className={`bubble ${sent ? "out" : "in"}`} aria-label={who}>
            <div className="bubble-head"><strong>{who}</strong> <time dateTime={m.at}>{formatAt(m.at)}</time></div>
            {!sent && m.autoAnswer && <p className="hint">{otherName} asked:</p>}
            <p className="bubble-text">{m.text}</p>
            {m.autoAnswer && (
              <div className="delivered">
                <span className="hint">Answered automatically:</span>
                <p className="bubble-text">{m.autoAnswer}</p>
                {m.autoAnswerSource && <p className="hint">{m.autoAnswerSource}</p>}
              </div>
            )}
            {sent && m.deliveredText && (
              <div className="delivered">
                <span className="hint">Sent as:</span>
                <p className="bubble-text">{m.deliveredText}</p>
                {m.aiVersion && <p className="hint">AI-suggested version sent</p>}
              </div>
            )}
            <p className="hint status">{m.status}</p>
          </li>
        );
      })}
    </ul>
  );
}
