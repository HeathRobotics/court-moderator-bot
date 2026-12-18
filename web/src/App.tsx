import { Link, Route, Routes } from "react-router-dom";

function Placeholder({ title }: { title: string }) {
  return (
    <main>
      <h1>{title}</h1>
    </main>
  );
}

export function App() {
  return (
    <>
      <header className="site">
        <div className="bar">
          <Link className="brand" to="/">Court Moderator</Link>
          <nav>
            <Link to="/new">New case</Link>
          </nav>
        </div>
      </header>
      <Routes>
        <Route path="/signin" element={<Placeholder title="Sign in" />} />
        <Route path="/" element={<Placeholder title="Your cases" />} />
        <Route path="/new" element={<Placeholder title="New case" />} />
        <Route path="/cases/:id" element={<Placeholder title="Case" />} />
        <Route path="/admin/invitations" element={<Placeholder title="Invitations" />} />
        <Route path="*" element={<Placeholder title="Page not found" />} />
      </Routes>
    </>
  );
}
