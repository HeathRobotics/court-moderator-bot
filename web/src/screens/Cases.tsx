import { FormEvent, useEffect, useState } from "react";
import { Link, useNavigate, useSearchParams } from "react-router-dom";
import { apiGet, apiPost } from "../api";
import { CONSENT_WEB } from "../consent";
import { useMe } from "../Shell";

interface CaseSummary { id: string; shortId: string; status: string; otherName: string; role: string }

export function Cases() {
  const me = useMe();
  const navigate = useNavigate();
  const [params] = useSearchParams();
  const invite = params.get("invite");
  const [cases, setCases] = useState<CaseSummary[] | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    apiGet<CaseSummary[]>("/api/cases")
      .then((list) => {
        if (list.length === 1) navigate(`/cases/${list[0].id}`, { replace: true });
        else setCases(list);
      })
      .catch((e: Error) => setError(e.message));
  }, [navigate]);

  return (
    <main>
      <h1>Your cases</h1>
      {me.textsPaused && (
        <div className="notice" role="status">
          <p>Texts are paused because you replied STOP. Reply START to (207) 531-5825 to resume.</p>
          <p className="hint">Replying STOP stops texts for all of your cases.</p>
        </div>
      )}
      {error && <p role="alert" className="error">{error}</p>}
      {!error && !cases && <p role="status">Loading…</p>}
      {cases && cases.length === 0 && (
        <p>
          You don't have a case yet.
          {invite && <> <Link className="button" to={`/new?invite=${encodeURIComponent(invite)}`}>Start a case</Link></>}
        </p>
      )}
      {cases && cases.length > 0 && (
        <ul className="cases">
          {cases.map((c) => (
            <li key={c.id}>
              <Link to={`/cases/${c.id}`} className="case-link">
                <strong>{c.otherName}</strong> <span className="hint">#{c.shortId}</span>
                <span className="status">{c.status}</span>
              </Link>
            </li>
          ))}
        </ul>
      )}
      <JoinForm />
    </main>
  );
}

function JoinForm() {
  const navigate = useNavigate();
  const [joinCode, setJoinCode] = useState("");
  const [consent, setConsent] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function submit(e: FormEvent) {
    e.preventDefault();
    setBusy(true); setError(null);
    try {
      const r = await apiPost<{ id: string }>("/api/cases/join", { joinCode, consent: true });
      navigate(`/cases/${r.id}`);
    } catch (err) {
      setError((err as Error).message);
      setBusy(false);
    }
  }

  return (
    <form className="card" onSubmit={submit}>
      <h2>Have a join code?</h2>
      {error && <p role="alert" className="error">{error}</p>}
      <label htmlFor="joinCode">6-digit join code</label>
      <input id="joinCode" type="text" inputMode="numeric" pattern="[0-9]{6}" maxLength={6} value={joinCode}
        onChange={(e) => setJoinCode(e.target.value)} required />
      <div className="consent">
        <input id="joinConsent" type="checkbox" checked={consent} onChange={(e) => setConsent(e.target.checked)} />
        <label htmlFor="joinConsent">{CONSENT_WEB}</label>
      </div>
      <button type="submit" disabled={busy || !consent || joinCode.length !== 6}>Join case</button>
    </form>
  );
}
