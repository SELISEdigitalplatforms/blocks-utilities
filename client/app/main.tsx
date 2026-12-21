import "@seliseblocks/genesis-os/lib";
import "./i18n";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { RouterProvider } from "react-router/dom";
import { NuqsAdapter } from "nuqs/adapters/react-router/v8";
import { MergeAnnouncementBanner } from "./components/merge-announcement/merge-announcement-banner";
import { Toaster } from "./components/ui-kits/toaster/toaster";
import QueryProvider from "./providers/query-provider";
import { router } from "./router";
import { ThemeProvider } from "@seliseblocks/genesis-os/providers";
import { BlocksAppLayout } from "@seliseblocks/genesis-os";
import { TooltipProvider } from "./components/ui-kits/tooltip/tooltip";
// DM Sans is bundled (optical size and weight axes, upright and italic) instead of loaded from
// Google Fonts: a third-party stylesheet cannot carry a stable integrity hash (ZAP 90003).
import "@fontsource-variable/dm-sans/opsz.css";
import "@fontsource-variable/dm-sans/opsz-italic.css";
import "./styles/globals.css";

const darkLogoUrl = "/utilities_logo_black.svg";
const lightLogoUrl = "/utilities_logo_white.svg";

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <QueryProvider>
      <NuqsAdapter>
        <ThemeProvider>
          <TooltipProvider>
            <BlocksAppLayout
              config={{
                name: "blocks-utilities",
                appLogoUrl: {
                  dark: lightLogoUrl,
                  light: darkLogoUrl,
                },
              }}
            >
              {/* Temporary: Blocks OS merge announcement (until 20 Dec 2026). */}
              <MergeAnnouncementBanner />
              <RouterProvider router={router} />
            </BlocksAppLayout>
            <Toaster />
          </TooltipProvider>
        </ThemeProvider>
      </NuqsAdapter>
    </QueryProvider>
  </StrictMode>,
);
