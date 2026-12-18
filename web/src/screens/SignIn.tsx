import { FormEvent, useState } from "react";
import { Link, useNavigate } from "react-router-dom";
import { apiPost } from "../api";

export function safeNext(next: string | undefined): string {
  return typeof next === "string" && (next === "/app/" || /^\/app\/(?![\/\\])/.test(next)) ? next : "/app/";
}

export function SignIn() {
  const navigate = useNavigate();
  const [phone, setPhone] = useState("");
  const [otp, setOtp] = useState("");
  const [step, setStep] = useState<"phone" | "code">("phone");
  const [info, setInfo] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function sendCode(e?: FormEvent) {
    e?.preventDefault();
    setBusy(true); setError(null);
    try {
      const r = await apiPost<{ message: string }>("/api/auth/code", { phone, mode: "signin" });
      setInfo(r.message); setStep("code");
    } catch (err) {
      setError((err as Error).message);
    } finally { setBusy(false); }
  }

  async function verify(e: FormEvent) {
    e.preventDefault();
    setBusy(true); setError(null);
    try {
      const r = await apiPost<{ next: string }>("/api/auth/verify", { phone, otp });
      navigate(safeNext(r.next).replace(/^\/app/, "") || "/");
    } catch (err) {
      setError((err as Error).message);
      setBusy(false);
    }
  }

  return (
    <main>
      <h1>Sign in</h1>
      {error && <p role="alert" className="error">{error}</p>}
      {step === "phone" ? (
        <form onSubmit={sendCode}>
          <label htmlFor="phone">Mobile number</label>
          <input id="phone" type="tel" autoComplete="tel" value={phone} onChange={(e) => setPhone(e.target.value)} required />
          <p><button type="submit" disabled={busy || !phone.trim()}>Send code</button></p>
        </form>
      ) : (
        <form onSubmit={verify}>
          {info && <p role="status">{info}</p>}
          <label htmlFor="otp">Code</label>
          <input id="otp" type="text" inputMode="numeric" autoComplete="one-time-code" value={otp} onChange={(e) => setOtp(e.target.value)} required />
          <p><button type="submit" disabled={busy || !otp.trim()}>Sign in</button></p>
          <p>
            <button type="button" className="secondary" disabled={busy} onClick={() => sendCode()}>Resend code</button>{" "}
            <button type="button" className="secondary" onClick={() => { setStep("phone"); setOtp(""); setInfo(null); setError(null); }}>Use a different number</button>
          </p>
        </form>
      )}
      <p><a href="/signup">New here? Sign up with your invitation code</a></p>
    </main>
  );
}
