import { Link, Route, Routes } from "react-router-dom";
import { Shell } from "./Shell";
import { AdminInvitations } from "./screens/AdminInvitations";
import { CaseView } from "./screens/CaseView";
import { Cases, JoinCase } from "./screens/Cases";
import { NewCase } from "./screens/NewCase";
import { SignIn } from "./screens/SignIn";

function Placeholder({ title }: { title: string }) {
  return (
    <main>
      <h1>{title}</h1>
    </main>
  );
}

export function App() {
  return (
    <Routes>
      <Route
        path="/signin"
        element={
          <>
            <header className="site">
              <div className="bar"><Link className="brand" to="/">Court Moderator</Link></div>
            </header>
            <SignIn />
          </>
        }
      />
      <Route element={<Shell />}>
        <Route path="/" element={<Cases />} />
        <Route path="/new" element={<NewCase />} />
        <Route path="/join" element={<JoinCase />} />
        <Route path="/cases/:id" element={<CaseView />} />
        <Route path="/admin/invitations" element={<AdminInvitations />} />
        <Route path="*" element={<Placeholder title="Page not found" />} />
      </Route>
    </Routes>
  );
}
