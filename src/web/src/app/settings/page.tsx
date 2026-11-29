import type { Metadata } from "next";
import { SETTINGS_COPY } from "@/components/account/copy";
import { SettingsPage } from "@/components/account/SettingsPage";

export const metadata: Metadata = { title: SETTINGS_COPY.title };

export default function Page() {
  return <SettingsPage />;
}
