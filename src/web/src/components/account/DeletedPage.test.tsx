import { render, screen, waitFor } from "@testing-library/react";
import { axeViolations } from "@/test/axe";

// The public page after "Delete everything" (docs/ux/delete-wording-draft.md 5.4 "After", 6.2). It claims a delete only
// with the one-shot marker the settings page writes after a confirmed delete (review AWR-10).

const { router, auth } = vi.hoisted(() => ({
  router: { replace: vi.fn(), push: vi.fn() },
  auth: { status: "unauthenticated" as "loading" | "authenticated" | "unauthenticated" | "error", user: null, refresh: vi.fn(), signOut: vi.fn() },
}));
vi.mock("next/navigation", () => ({ useRouter: () => router, usePathname: () => "/deleted" }));
vi.mock("../AuthProvider", () => ({ useAuth: () => auth }));

import { templateFor } from "../AppShell";
import { markErased } from "./accountFlow";
import { DeletedPage } from "./DeletedPage";

const CLAIM = "Your Tether data was deleted.";

beforeEach(() => {
  auth.status = "unauthenticated";
  router.replace.mockClear();
  window.sessionStorage.clear();
});

describe("DeletedPage: straight after a confirmed delete (the marker is there)", () => {
  it("the heading has the focus and says what happened; no sign-in is asked for, no live region; no axe violations", async () => {
    markErased();
    const { container } = render(<DeletedPage />);
    const h1 = await screen.findByRole("heading", { level: 1, name: CLAIM });
    await waitFor(() => expect(h1).toHaveFocus());
    expect(screen.getByText("You are signed out.")).toBeInTheDocument();
    expect(screen.queryByRole("button")).toBeNull();
    expect(screen.queryByRole("link")).toBeNull();
    expect(container.querySelectorAll('[role="status"],[role="alert"],[aria-live]')).toHaveLength(0);
    expect(container.textContent).not.toMatch(/google/i); // the conditional "stays" line: no Google copy can exist yet
    expect(router.replace).not.toHaveBeenCalled();
    expect(await axeViolations(container)).toEqual([]);
  });

  it("the marker is spent by the first read: nothing of this app stays in storage, and a reload makes no claim", async () => {
    markErased();
    const first = render(<DeletedPage />);
    await screen.findByRole("heading", { level: 1, name: CLAIM });
    expect(window.sessionStorage.length).toBe(0);
    first.unmount();
    render(<DeletedPage />); // the same address again
    expect(await screen.findByRole("heading", { level: 1, name: "You are signed out." })).toBeInTheDocument();
    expect(screen.queryByText(CLAIM)).toBeNull();
  });

  it("the server cannot be asked just then: the claim still shows, because the marker proves the delete", async () => {
    markErased();
    auth.status = "error";
    render(<DeletedPage />);
    expect(await screen.findByRole("heading", { level: 1, name: CLAIM })).toBeInTheDocument();
    expect(router.replace).not.toHaveBeenCalled();
  });

  it("keeps the claim across a re-render of the same page (the read is remembered, not repeated)", async () => {
    markErased();
    const r = render(<DeletedPage />);
    await screen.findByRole("heading", { level: 1, name: CLAIM });
    r.rerender(<DeletedPage />);
    expect(screen.getByRole("heading", { level: 1, name: CLAIM })).toBeInTheDocument();
  });
});

describe("DeletedPage: opened without a delete (no marker)", () => {
  it("signed out: only the sentence that is true, as the heading with the focus; no claim that anything was deleted; no axe violations", async () => {
    const { container } = render(<DeletedPage />);
    const h1 = await screen.findByRole("heading", { level: 1, name: "You are signed out." });
    await waitFor(() => expect(h1).toHaveFocus());
    expect(container.textContent).toBe("You are signed out.");
    expect(screen.queryByText(CLAIM)).toBeNull();
    expect(router.replace).not.toHaveBeenCalled();
    expect(await axeViolations(container)).toEqual([]);
  });

  it("the server cannot be asked: nothing is known, so nothing is claimed; the visitor goes to the sign-in page", async () => {
    auth.status = "error";
    const { container } = render(<DeletedPage />);
    await waitFor(() => expect(router.replace).toHaveBeenCalledWith("/signin"));
    expect(screen.queryByRole("heading")).toBeNull();
    expect(container.textContent).not.toMatch(/deleted|signed out/i);
  });
});

describe("DeletedPage: either way", () => {
  it("is laid out like the sign-in page (the Auth template) and needs no session", () => {
    expect(templateFor("/deleted")).toBe("auth");
  });

  it("while the sign-in state is unknown nothing is claimed yet", () => {
    markErased();
    auth.status = "loading";
    render(<DeletedPage />);
    expect(screen.queryByRole("heading")).toBeNull();
    expect(screen.getByText("Getting ready.")).toBeInTheDocument();
  });

  it.each([true, false])("a signed-in visitor is never told their data was deleted or that they are signed out: they are sent home (marker: %s)", async (marked) => {
    if (marked) markErased();
    auth.status = "authenticated";
    render(<DeletedPage />);
    await waitFor(() => expect(router.replace).toHaveBeenCalledWith("/"));
    expect(screen.queryByText(CLAIM)).toBeNull();
    expect(screen.queryByText("You are signed out.")).toBeNull();
  });

  it("touches nothing in browser storage but its own marker", async () => {
    window.localStorage.setItem("tether.prefs.v1", "{}");
    window.sessionStorage.setItem("tether.signin.next", "/courses");
    markErased();
    render(<DeletedPage />);
    await screen.findByRole("heading", { level: 1, name: CLAIM });
    expect(window.localStorage.getItem("tether.prefs.v1")).toBe("{}");
    expect(Object.keys(window.sessionStorage)).toEqual(["tether.signin.next"]);
  });
});
