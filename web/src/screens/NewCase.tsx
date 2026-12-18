import { FormEvent, useState } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { apiPost } from "../api";

export function NewCase() {
  const [params] = useSearchParams();
  const [invitationCode, setInvitationCode] = useState(params.get("invite") ?? "");
  const [otherParentName, setOtherParentName] = useState("");
  const [created, setCreated] = useState<{ id: string; joinCode: string; name: string } | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function submit(e: FormEvent) {
    e.preventDefault();
    setBusy(true); setError(null);
    try {
      const name = otherParentName.trim();
      const r = await apiPost<{ id: string; shortId: string; joinCode: string }>("/api/cases", { invitationCode, otherParentName: name });
      setCreated({ id: r.id, joinCode: r.joinCode, name });
    } catch (err) {
      setError((err as Error).message);
    } finally { setBusy(false); }
  }

  if (created) {
    return (
      <main>
        <h1>Case created</h1>
        <p className="statement" aria-label="Join code">{created.joinCode}</p>
        <p>
          Give this code to {created.name}. They can sign up at portal.heathrobotics.io/signup or text JOIN {created.joinCode} to (207) 531-5825.
        </p>
        <p><Link className="button" to={`/cases/${created.id}`}>Go to case</Link></p>
      </main>
    );
  }

  return (
    <main>
      <h1>New case</h1>
      {error && <p role="alert" className="error">{error}</p>}
      <form onSubmit={submit}>
        <label htmlFor="invitationCode">Invitation code</label>
        <input id="invitationCode" type="text" value={invitationCode} onChange={(e) => setInvitationCode(e.target.value)} required />
        <label htmlFor="otherName">Other parent's name</label>
        <input id="otherName" type="text" value={otherParentName} onChange={(e) => setOtherParentName(e.target.value)} required />
        <p><button type="submit" disabled={busy || !invitationCode.trim() || !otherParentName.trim()}>Create case</button></p>
      </form>
    </main>
  );
}
