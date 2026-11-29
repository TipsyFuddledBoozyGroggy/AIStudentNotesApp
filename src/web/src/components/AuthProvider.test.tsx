import { render, screen, waitFor } from "@testing-library/react";
import * as db from "@/mocks/db";
import { AuthProvider, useAuth } from "./AuthProvider";

// A page restored from the back-forward cache comes back as it was left. After a sign-out or "Delete everything"
// (account.v1: the deleted page is a full page load) Back must not go on showing the account.

vi.mock("next/navigation", () => ({ usePathname: () => "/", useRouter: () => ({ replace: vi.fn(), push: vi.fn() }) }));

function Who() {
  const { status, user } = useAuth();
  return <p data-testid="who">{status === "authenticated" ? `in:${user?.id}` : status}</p>;
}

const pageShow = (persisted: boolean) => {
  const e = new Event("pageshow");
  Object.defineProperty(e, "persisted", { value: persisted });
  window.dispatchEvent(e);
};

describe("AuthProvider", () => {
  it("asks again who is signed in when the page is restored from the back-forward cache, not on an ordinary load", async () => {
    db.signIn("student@example.invalid");
    render(
      <AuthProvider>
        <Who />
      </AuthProvider>,
    );
    await waitFor(() => expect(screen.getByTestId("who")).toHaveTextContent("in:user-student"));

    db.eraseCurrentUser(); // the account was deleted (or signed out) after this page was left
    pageShow(false);
    await new Promise((r) => setTimeout(r, 20));
    expect(screen.getByTestId("who")).toHaveTextContent("in:user-student"); // an ordinary load already asked

    pageShow(true);
    await waitFor(() => expect(screen.getByTestId("who")).toHaveTextContent("unauthenticated"));
  });
});
