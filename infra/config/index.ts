import { EnvironmentConfig } from './types';
import { dev } from './dev';
import { prod } from './prod';

const configs: Record<string, EnvironmentConfig> = { dev, prod };

/** Resolves `-c env=<name>` (default 'dev') to its configuration. */
export function getConfig(envName: string | undefined): EnvironmentConfig {
  const name = envName ?? 'dev';
  const config = configs[name];
  if (!config) {
    throw new Error(`Unknown environment '${name}'. Expected one of: ${Object.keys(configs).join(', ')}`);
  }
  return config;
}

export * from './types';
