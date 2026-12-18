/**
 * Vercel and Railway are hidden while DeployAt is Coolify-only (2026-12-17). The providers, their
 * OAuth flows and their deploy paths stay in the code and its tests; this only stops the UI from
 * offering them. Someone who already connected one still sees it, so it can be managed or removed.
 */
export const LEGACY_PROVIDERS_ENABLED = false;
