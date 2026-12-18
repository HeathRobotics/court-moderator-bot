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
  // A join code carried from /signup (an existing account): stay here so the join form is reachable.
  const join = params.get("join");
  const [cases, setCases] = useState<CaseSummary[] | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (invite) {
      navigate(`/new?invite=${encodeURIComponent(invite)}`, { replace: true });
      return;
    }
    apiGet<CaseSummary[]>("/api/cases")
      .then((list) => {
        if (list.length === 1 && join === null) navigate(`/cases/${list[0].id}`, { replace: true });
        else setCases(list);
      })
      .catch((e: Error) => setError(e.message));
  }, [navigate, invite, join]);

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
      {cases && cases.length === 0 && <p>You don't have a case yet.</p>}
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
      <JoinForm initialCode={join ?? ""} />
    </main>
  );
}

/** The join form on its own page (linked from the header), so a user with one case can always reach it. */
export function JoinCase() {
  const [params] = useSearchParams();
  return (
    <main>
      <h1>Join a case</h1>
      <JoinForm initialCode={params.get("code") ?? ""} />
    </main>
  );
}

function JoinForm({ initialCode }: { initialCode: string }) {
  const navigate = useNavigate();
  const [joinCode, setJoinCode] = useState(initialCode.replace(/\D/g, "").slice(0, 6));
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
        onChange={(e) => setJoinCode(e.target.value.replace(/\D/g, ""))} required />
      <div className="consent">
        <input id="joinConsent" type="checkbox" checked={consent} onChange={(e) => setConsent(e.target.checked)} />
        <label htmlFor="joinConsent">{CONSENT_WEB}</label>
      </div>
      <p className="hint">Replying STOP stops texts for all of your cases, because every case uses the same number.</p>
      <button type="submit" disabled={busy || !consent || joinCode.length !== 6}>Join case</button>
    </form>
  );
}
