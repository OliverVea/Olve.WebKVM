import {
  config,
  helmTarget,
  secret,
  secretRef,
  z,
  type Secret,
} from '@olivervea/pipelines';

export const GITHUB_TOKEN = secret(
  'GITHUB_TOKEN',
  'GitHub read token used to fetch the repo tarball.',
);
export const SSH_PRIVATE_KEY = secret(
  'SSH_PRIVATE_KEY',
  'SSH key for ssh deploy targets: pulling the image and running helm on the host.',
);
export const BETA_TOKEN = secret(
  'BETA_TOKEN',
  'Machine token of beta (its Auth:Tokens:beta-test): beta-test runs the API tests with it.',
);
export const DEX_GITHUB_SECRET_BETA = secret(
  'DEX_GITHUB_SECRET_BETA',
  "Client secret of beta's GitHub OAuth app, which beta's bundled Dex signs users in through.",
);
export const DEX_GITHUB_SECRET_PROD = secret(
  'DEX_GITHUB_SECRET_PROD',
  "Client secret of prod's GitHub OAuth app, which prod's bundled Dex signs users in through.",
);

export const IMAGE = config(
  'image',
  'Where the app image is pushed.',
  z.object({
    repository: z
      .string()
      .describe('Registry repository, e.g. registry.example.com/olve-webkvm.'),
    registryMap: z
      .record(z.string(), z.string())
      .optional()
      .describe(
        'Pull-through caches for the base images (registry → mirror prefix); unset = none.',
      ),
  }),
);

// The same shape as Olve.Pipelines' own `auth`: the chart maps it onto Auth__* (src/deploy/helm/values.yaml).
const Auth = z.discriminatedUnion('mode', [
  z.object({
    mode: z
      .literal('none')
      .describe(
        'Every endpoint is anonymous. Only for local or trusted-network instances.',
      ),
  }),
  z.object({
    mode: z
      .literal('dex')
      .describe('A Dex with a GitHub upstream: the bundled one, or an existing one.'),
    issuer: z
      .url()
      .describe(
        "Bundled: https://<host>/dex (the edge routes /dex to the Dex Service). Existing: that Dex's issuer.",
      ),
    bundled: z
      .boolean()
      .default(true)
      .describe(
        'false: use an existing Dex at `issuer` instead of running one; it must have `clientId` as a public static client with https://<host>/callback as a redirect URI (and load groups for allow.orgs).',
      ),
    clientId: z.string().default('olve-webkvm'),
    frontendClientId: z.string().optional(),
    allow: z
      .object({
        subjects: z
          .array(z.string())
          .default([])
          .describe('Stable subject ids (sub), matched exactly.'),
        users: z
          .array(z.string())
          .default([])
          .describe("GitHub logins, matched against Dex's preferred_username claim."),
        orgs: z
          .array(z.string())
          .default([])
          .describe('GitHub orgs or org:team, matched against the groups claim.'),
        emails: z.array(z.string()).default([]),
      })
      .prefault({})
      .describe('Who may use the service; the chart refuses dex mode without an entry.'),
  }),
]);

// The bundled Dex's GitHub OAuth app per stage (callback URL <issuer>/callback). The chart renders its
// Secret; one entry per stage, so each deploy reads only its own stage's secret.
const dexGitHub = <const N extends string>(stage: string, clientSecret: Secret<N>) =>
  config(
    `dex${stage}`,
    `The GitHub OAuth app ${stage.toLowerCase()}'s bundled Dex signs users in through; unset with an existing Dex (auth.bundled: false).`,
    z
      .object({
        clientId: z.string().describe("The GitHub OAuth app's Client ID."),
        clientSecret: secretRef(clientSecret),
      })
      // null, not undefined, when unset: an undefined entry isn't delivered to the deploy step, which
      // then fails resolving `dex.github`; null reaches the chart as its own default (no GitHub app).
      .nullable()
      .default(null),
  );
export const DEX_BETA = dexGitHub('Beta', DEX_GITHUB_SECRET_BETA);
export const DEX_PROD = dexGitHub('Prod', DEX_GITHUB_SECRET_PROD);

// beta-test's machine token, from the BETA_TOKEN secret: deploy-beta passes it to the chart, which sets
// Auth:Tokens:beta-test to its sha256. null = unset (then target.beta.set may give the hash itself).
export const BETA_TEST = config(
  'betaTest',
  "beta-test's machine token on beta: `token: { secret: BETA_TOKEN }`; deploy-beta sets the hash.",
  z
    .object({ token: secretRef(BETA_TOKEN) })
    // null, not undefined, when unset: an undefined entry isn't delivered to the deploy step.
    .nullable()
    .default(null),
);

export const FIRMWARE_EMU = config(
  'firmwareEmu',
  "firmware-emu's emulated device on beta: the host it dials for beta's device link (wss), reachable from a step pod; unset = the step fails, and with it the run.",
  z
    .object({ linkHost: z.string().describe('e.g. kvm-link-beta.example.com') })
    .nullable()
    .default(null),
);

const Sha256Hex = z.string().regex(/^[0-9a-f]{64}$/);

export const BETA_DEVICES = config(
  'betaDevices',
  "beta-device: beta's device switches it updates over Wi-Fi, in order (it signs in with betaTest's token); a failure stops the rest. Unset = skipped.",
  z
    .object({
      units: z
        .array(
          z.object({
            switch: z.string().describe("The device switch's key on beta."),
            bootloaders: z
              .array(Sha256Hex)
              .default([])
              .describe('Bootloader SHA-256s it may run; empty = reported, not checked.'),
            minFreeHeapBytes: z
              .number()
              .int()
              .default(32768)
              .describe(
                'The lowest free heap since boot it may report on trial (the firmware warns under 16 KB).',
              ),
            transfers: z
              .number()
              .int()
              .default(0)
              .describe(
                'When the firmware changed: held updates to the trial, each timed and rejected back, before the one it keeps; a crash (a boot after a panic or watchdog reset) or a transfer that fails fails the step.',
              ),
            kvm: z
              .boolean()
              .default(false)
              .describe(
                'It is on a KVM (the virtual XIAO: the KVM twin): the input across the restart and JP1 against the serial log are checked, and every input is pressed through WebKVM on every run.',
              ),
          }),
        )
        .describe('Device switch keys and what to check on each, in order.'),
    })
    .nullable()
    .default(null),
);

export const PROD_DEVICE_TOKEN = secret(
  'PROD_DEVICE_TOKEN',
  "Machine token of prod (its Auth:Tokens:device-rollout): prod-devices updates prod's devices with it.",
);

export const DEVICE_ROLLOUT = config(
  'deviceRollout',
  "prod-devices' machine token on prod: `token: { secret: PROD_DEVICE_TOKEN }`; deploy-prod sets the hash (Auth:Tokens:device-rollout). Set apart from prodDevices, so the token can be on prod while no device is updated.",
  z
    .object({ token: secretRef(PROD_DEVICE_TOKEN) })
    // null, not undefined, when unset: an undefined entry isn't delivered to the deploy step.
    .nullable()
    .default(null),
);

export const PROD_DEVICES = config(
  'prodDevices',
  "prod-devices: prod's device switches it updates over Wi-Fi, in order (it signs in with deviceRollout's token). Unset = skipped.",
  z
    .object({
      units: z
        .array(z.string())
        // At least one, checked in the refine below: the service doesn't support minItems in a config schema.
        .describe(
          'Device switch keys, in order: the first is the canary; a failure stops the rest.',
        ),
      usbSwitch: z.string().describe("The USB switch's key: it is never the canary."),
      bootloaders: z
        .record(z.string(), z.array(Sha256Hex))
        .default({})
        .describe(
          "Each unit's allowed bootloader SHA-256s; a unit without an entry is reported, not checked.",
        ),
      minFreeHeapBytes: z.number().int().default(32768),
    })
    .refine((p) => p.units.length > 0, { message: 'units needs at least one switch' })
    .refine((p) => p.units[0] !== p.usbSwitch, {
      message: 'the USB switch is never the canary',
    })
    .nullable()
    .default(null),
);

export const BUTTON_BOX_KEY = secret(
  'BUTTON_BOX_KEY',
  "The button box's AES-128 key, 32 hex digits: the button listener checks the box's frames with it.",
);
export const BUTTON_LISTENER_TOKEN = secret(
  'BUTTON_LISTENER_TOKEN',
  "Machine token of prod (its Auth:Tokens:button-listener): the button listener asks prod's switches to change with it.",
);

// The button listener on prod (src/deploy/helm/templates/button-listener.yaml): the host's Bluetooth hears the button
// box, and the listener switches through prod's API. One adapter, one listener: beta gets none.
export const BUTTON_LISTENER = config(
  'buttonListener',
  'The button listener on prod: the node whose Bluetooth hears the box, the box, and which switch each output slot names. Unset = no listener.',
  z
    .object({
      node: z
        .string()
        .describe(
          'The node (kubernetes.io/hostname) whose Bluetooth adapter the listener uses.',
        ),
      hciDev: z
        .number()
        .int()
        .min(0)
        .default(0)
        .describe("The adapter's index: 0 = hci0."),
      boxAddress: z
        .string()
        .regex(/^[0-9A-F]{2}(:[0-9A-F]{2}){5}$/)
        .describe("The box's BLE address, XX:XX:XX:XX:XX:XX."),
      outputs: z
        .record(z.string(), z.string().nullable())
        .default({})
        .describe(
          'Output slot ("1" to "4") → switch key, or null for none. A slot without a switch logs "no switch".',
        ),
      minCounter: z
        .number()
        .int()
        .min(0)
        .default(0)
        .describe(
          'The lowest frame counter that may run, under the counter the listener keeps: set it to the last counter run elsewhere when the listener moves.',
        ),
      key: secretRef(BUTTON_BOX_KEY),
      token: secretRef(BUTTON_LISTENER_TOKEN),
    })
    // null, not undefined, when unset: an undefined entry isn't delivered to the deploy step.
    .nullable()
    .default(null),
);

export const AUTH = config('auth', 'How users sign in to the deployed service.', Auth);

const stageOverrides = {
  auth: Auth.optional().describe('Replaces `auth` for this target.'),
};
export const TARGET = config(
  'target',
  'Where beta and prod are deployed: inCluster or ssh.',
  z.object({
    beta: helmTarget({ release: 'olve-webkvm' }, stageOverrides),
    prod: helmTarget({ release: 'olve-webkvm' }, stageOverrides),
  }),
);
