import { ProviderName } from '../models/api.models';

export function isVercelProvider(providerName: string): boolean {
  return providerName === ProviderName.Vercel;
}

export function isRailwayProvider(providerName: string): boolean {
  return providerName === ProviderName.Railway;
}

export function isCoolifyProvider(providerName: string): boolean {
  return providerName === ProviderName.Coolify;
}
