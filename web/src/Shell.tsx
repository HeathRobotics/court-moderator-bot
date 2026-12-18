import { useEffect, useState } from "react";
import { Link, Outlet, useOutletContext } from "react-router-dom";
import { apiGet, apiPost } from "./api";

export interface Me { name: string; phone: string; isOperator: boolean; textsPaused: boolean }

export function useMe() {
  return useOutletContext<Me>();
}

export function Shell() {
  const [me, setMe] = useState<Me | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    apiGet<Me>("/api/me").then(setMe).catch((e: Error) => setError(e.message));
  }, []);

  async function signOut() {
    try { await apiPost("/api/auth/logout", {}); } catch { /* sign-in page is still the right place */ }
    window.location.assign("/app/signin");
  }

  return (
    <>
      <header className="site">
        <div className="bar">
          <Link className="brand" to="/">Court Moderator</Link>
          <nav>
            <Link to="/new">New case</Link>
            <Link to="/join">Join a case</Link>
            {me?.isOperator && <Link to="/admin/invitations">Invitations</Link>}
            {me && <span className="who">{me.name}</span>}
            {me && <button type="button" className="linkish" onClick={signOut}>Sign out</button>}
          </nav>
        </div>
      </header>
      {error ? <main><p role="alert" className="error">{error}</p></main>
        : !me ? <main><p role="status">Loading…</p></main>
        : <Outlet context={me} />}
    </>
  );
}
