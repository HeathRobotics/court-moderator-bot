import { FormEvent, useCallback, useEffect, useState } from "react";
import { ApiError, apiGet, apiPost } from "../api";
import { useMe } from "../Shell";

interface Invitation {
  code: string; note?: string | null; createdAt: string; expiresAt: string;
  status: "unused" | "used" | "expired"; usedByName?: string | null; usedAt?: string | null; caseShortId?: string | null;
}
interface Created { code: string; expiresAt: string }

const date = (iso: string) => new Date(iso).toLocaleDateString();

export function AdminInvitations() {
  const me = useMe();
  const [list, setList] = useState<Invitation[] | null>(null);
  const [forbidden, setForbidden] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [note, setNote] = useState("");
  const [busy, setBusy] = useState(false);
  const [created, setCreated] = useState<Created | null>(null);
  const [copyState, setCopyState] = useState<"idle" | "copied" | "failed">("idle");

  const load = useCallback(() => {
    apiGet<Invitation[]>("/api/admin/invitations")
      .then(setList)
      .catch((e: Error) => {
        if (e instanceof ApiError && e.status === 403) setForbidden(true);
        else setError(e.message);
      });
  }, []);

  useEffect(() => { if (me.isOperator) load(); }, [me.isOperator, load]);

  if (!me.isOperator || forbidden) return <main><h1>Not available</h1></main>;

  const line = created
    ? `Sign up at portal.heathrobotics.io/signup with invitation code ${created.code}. It expires on ${date(created.expiresAt)}.`
    : "";

  async function submit(e: FormEvent) {
    e.preventDefault();
    setBusy(true); setError(null); setCopyState("idle");
    try {
      const trimmed = note.trim();
      const r = await apiPost<Created>("/api/admin/invitations", trimmed ? { note: trimmed } : {});
      setCreated(r);
      setNote("");
      load();
    } catch (err) {
      setError((err as Error).message);
    } finally {
      setBusy(false);
    }
  }

  async function copy() {
    try {
      await navigator.clipboard.writeText(line);
      setCopyState("copied");
    } catch {
      setCopyState("failed");
    }
  }

  return (
    <main>
      <h1>Invitations</h1>
      <form className="card" onSubmit={submit}>
        <label htmlFor="note">Note (optional)</label>
        <input id="note" type="text" maxLength={100} value={note} onChange={(e) => setNote(e.target.value)} />
        <p><button type="submit" disabled={busy}>Create invitation</button></p>
      </form>
      {error && <p role="alert" className="error">{error}</p>}
      {created && (
        <div className="card" role="status">
          <p className="hint">New invitation code</p>
          <p className="code">{created.code}</p>
          <p>{line}</p>
          <button type="button" className="secondary" onClick={copy}>Copy</button>
          {copyState === "copied" && <span className="hint"> Copied</span>}
          {copyState === "failed" && <span className="hint"> Couldn't copy; select the text above instead.</span>}
        </div>
      )}
      {!list && !error && <p role="status">Loading…</p>}
      {list && list.length === 0 && <p>No invitations yet.</p>}
      {list && list.length > 0 && (
        <div className="table-wrap">
          <table>
            <thead>
              <tr><th>Code</th><th>Note</th><th>Status</th><th>Used by</th><th>Created</th><th>Expires</th></tr>
            </thead>
            <tbody>
              {list.map((i) => (
                <tr key={i.code}>
                  <td><code>{i.code}</code></td>
                  <td>{i.note}</td>
                  <td className="status-cap">{i.status}</td>
                  <td>{i.usedByName}{i.caseShortId && <span className="hint"> #{i.caseShortId}</span>}</td>
                  <td>{date(i.createdAt)}</td>
                  <td>{date(i.expiresAt)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </main>
  );
}
