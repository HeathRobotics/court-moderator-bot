import { useCallback, useEffect, useState } from "react";
import { useParams } from "react-router-dom";
import { apiGet, apiPost } from "../api";
import { MessageList, PortalMessage } from "../components/MessageList";

interface CaseDetail { id: string; shortId: string; status: string; otherName: string; joinCode?: string }
interface Page { messages: PortalMessage[]; earlier: boolean }

export function CaseView() {
  const { id } = useParams();
  const [detail, setDetail] = useState<CaseDetail | null>(null);
  const [messages, setMessages] = useState<PortalMessage[] | null>(null);
  const [earlier, setEarlier] = useState(false);
  const [joinCode, setJoinCode] = useState<string | undefined>();
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const load = useCallback(async () => {
    setError(null);
    try {
      const [d, p] = await Promise.all([
        apiGet<CaseDetail>(`/api/cases/${id}`),
        apiGet<Page>(`/api/cases/${id}/messages`),
      ]);
      setDetail(d); setJoinCode(d.joinCode); setMessages(p.messages); setEarlier(p.earlier);
    } catch (e) {
      setError((e as Error).message);
    }
  }, [id]);

  useEffect(() => { load(); }, [load]);

  async function loadEarlier() {
    if (!messages?.length) return;
    setBusy(true); setError(null);
    try {
      const p = await apiGet<Page>(`/api/cases/${id}/messages?before=${encodeURIComponent(messages[0].at)}`);
      setMessages([...p.messages, ...messages]); setEarlier(p.earlier);
    } catch (e) { setError((e as Error).message); } finally { setBusy(false); }
  }

  async function newCode() {
    setBusy(true); setError(null);
    try {
      const r = await apiPost<{ joinCode: string }>(`/api/cases/${id}/join-code`, {});
      setJoinCode(r.joinCode);
    } catch (e) { setError((e as Error).message); } finally { setBusy(false); }
  }

  if (!detail) {
    return (
      <main>
        {error ? <p role="alert" className="error">{error}</p> : <p role="status">Loading…</p>}
      </main>
    );
  }

  return (
    <main>
      <h1>{detail.otherName} <span className="hint">#{detail.shortId}</span></h1>
      <p className="meta">{detail.status}</p>
      {error && <p role="alert" className="error">{error}</p>}
      {detail.status.toLowerCase() === "pending" && (
        <div className="card">
          <p>Waiting for {detail.otherName} to join.</p>
          {joinCode && <p>Join code: <strong>{joinCode}</strong></p>}
          <button type="button" onClick={newCode} disabled={busy}>New code</button>
        </div>
      )}
      <p><button type="button" className="secondary" onClick={load} disabled={busy}>Refresh</button></p>
      {earlier && <p><button type="button" className="secondary" onClick={loadEarlier} disabled={busy}>Load earlier</button></p>}
      {messages ? <MessageList messages={messages} otherName={detail.otherName} /> : <p role="status">Loading…</p>}
    </main>
  );
}
