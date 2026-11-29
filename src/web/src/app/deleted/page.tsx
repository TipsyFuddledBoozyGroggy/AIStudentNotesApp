import type { Metadata } from "next";
import { ERASE_COPY } from "@/components/account/copy";
import { DeletedPage } from "@/components/account/DeletedPage";

// The tab title is the one sentence that is true for everyone who can see this page ("You are signed out."): the claim
// that data was deleted is made only inside the page, and only with its one-shot marker (review AWR-10).
export const metadata: Metadata = { title: ERASE_COPY.deleted.body };

export default function Page() {
  return <DeletedPage />;
}
