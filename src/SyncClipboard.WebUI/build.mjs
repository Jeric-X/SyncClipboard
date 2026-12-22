import { execSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { existsSync, readdirSync, readFileSync, writeFileSync } from 'node:fs'

function files(directory) {
  if (!existsSync(directory)) return []
  return readdirSync(directory, { recursive: true, withFileTypes: true })
    .filter(entry => entry.isFile())
    .map(entry => entry.parentPath + '/' + entry.name)
}

function fingerprint(paths) {
  const hash = createHash('sha256')
  for (const path of paths.filter(existsSync).sort()) {
    const data = readFileSync(path)
    hash.update(JSON.stringify([path, data.length])).update(data)
  }
  return hash.digest('hex')
}

function matches(stamp, value) {
  return existsSync(stamp) && readFileSync(stamp, 'utf8') === value
}

const configuration = process.argv[2] ?? 'Release'
if (!/^[a-z0-9][a-z0-9_.-]*$/i.test(configuration)) {
  throw new Error('Invalid WebUI build configuration')
}
const mode = configuration.toLowerCase() === 'debug' ? 'development' : 'production'
const output = `dist/${configuration}`

const dependencies = fingerprint(['package.json', 'package-lock.json', '.npmrc'])
const installStamp = 'node_modules/.webui-install'
const installKey = [process.version, process.platform, process.arch, dependencies].join(':')
if (!matches(installStamp, installKey)) {
  execSync('npm ci --include=dev', { stdio: 'inherit' })
  writeFileSync(installStamp, installKey)
}

// Include paths as well as contents so deletions and renames invalidate the build.
const inputs = fingerprint([
  'build.mjs',
  'index.html',
  'tsconfig.json',
  'vite.config.ts',
  '.env',
  '.env.local',
  `.env.${mode}`,
  `.env.${mode}.local`,
  ...files('src'),
  ...files('public'),
])
const buildStamp = `node_modules/.webui-build-${configuration}`
const buildKey = () => [installKey, inputs, fingerprint(files(output))].join(':')
if (!matches(buildStamp, buildKey())) {
  // Vite's mode selects .env files, while NODE_ENV selects the Vue runtime.
  execSync(`npm run build -- --mode ${mode} --outDir ${output}`, {
    stdio: 'inherit',
    env: { ...process.env, NODE_ENV: mode },
  })
  const html = readFileSync(`${output}/index.html`, 'utf8')
  for (const [, file] of html.matchAll(/(?:src|href)="\.\/([^"]+)"/g)) {
    if (!existsSync(`${output}/${file}`)) {
      throw new Error('Missing WebUI asset: ' + file)
    }
  }
  writeFileSync(buildStamp, buildKey())
}
