import { z } from 'zod';

// The CSP has no 'unsafe-eval'. Zod compiles its parsers with `new Function` unless told not to, and the
// attempt alone is a CSP violation. app.config.ts loads this module in an app initializer, which finishes
// before the router loads any route, so it runs before the first schema is created. It is loaded
// dynamically so that zod stays out of the initial bundle.
z.config({ jitless: true });
