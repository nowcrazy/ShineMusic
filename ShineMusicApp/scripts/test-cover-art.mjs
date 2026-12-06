/** Exercise the real CoverArt SFC with Vue's renderer, without a browser or network. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import test from 'node:test'
import ts from 'typescript'
import { compileScript, parse } from '@vue/compiler-sfc'
import * as Vue from 'vue'

const filename = new URL('../src/components/CoverArt.vue', import.meta.url)
const { descriptor } = parse(fs.readFileSync(filename, 'utf8'), { filename: filename.pathname })
const compiled = compileScript(descriptor, { id: 'cover-art-test', inlineTemplate: true })
const javascript = ts.transpileModule(compiled.content, {
  compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.CommonJS },
}).outputText
const module = { exports: {} }
const AudioLines = { render: () => Vue.h('audio-lines') }
vm.runInNewContext(`(function(require,module,exports){${javascript}\n})`)(dependency => {
  if (dependency === 'vue') return Vue
  if (dependency === 'lucide-vue-next') return { AudioLines }
  throw new Error(`Unexpected dependency ${dependency}`)
}, module, module.exports)
const CoverArt = module.exports.default

const node = (type, text = '') => ({ type, text, props: {}, children: [], parent: null })
function remove(child) {
  if (child.parent) {
    const siblings = child.parent.children
    siblings.splice(siblings.indexOf(child), 1)
    child.parent = null
  }
}
const renderer = Vue.createRenderer({
  createElement: type => node(type),
  createText: text => node('#text', text),
  createComment: text => node('#comment', text),
  setText: (target, text) => { target.text = text },
  setElementText: (target, text) => { target.text = text; target.children = [] },
  parentNode: target => target.parent,
  nextSibling: target => target.parent?.children[target.parent.children.indexOf(target) + 1] ?? null,
  patchProp: (target, key, previous, next) => { target.props[key] = next },
  insert(child, parent, anchor = null) {
    remove(child)
    const index = anchor ? parent.children.indexOf(anchor) : -1
    parent.children.splice(index < 0 ? parent.children.length : index, 0, child)
    child.parent = parent
  },
  remove,
})
function mount(src, extra = {}) {
  const props = Vue.reactive({ src, seed: 'Test song', ...extra })
  const root = node('root')
  const app = renderer.createApp({ render: () => Vue.h(CoverArt, props) })
  app.mount(root)
  const find = type => {
    const visit = target => target.type === type ? target : target.children.map(visit).find(Boolean)
    return visit(root)
  }
  const allImages = () => {
    const visit = target => [...(target.type === 'image' ? [target] : []), ...target.children.flatMap(visit)]
    return visit(root)
  }
  return { props, find, allImages, dispose: () => app.unmount() }
}
const loaded = image => String(image.props.class).split(' ').includes('is-loaded')

test('a pending cover keeps a visible placeholder until its load event', async () => {
  const h = mount('/cover-a.jpg')
  assert.ok(h.find('audio-lines'))
  assert.equal(loaded(h.find('image')), false)
  h.find('image').props.onLoad()
  await Vue.nextTick()
  assert.equal(h.find('audio-lines'), undefined)
  assert.equal(loaded(h.find('image')), true)
  h.dispose()
})

test('a failed cover keeps its placeholder and a changed source can load successfully', async () => {
  const h = mount('/cover-a.jpg')
  h.find('image').props.onError()
  await Vue.nextTick()
  assert.ok(h.find('audio-lines'))
  assert.equal(h.find('image'), undefined)
  h.props.src = '/cover-b.jpg'
  await Vue.nextTick()
  assert.equal(h.find('image').props.src, '/cover-b.jpg')
  assert.equal(loaded(h.find('image')), false)
  h.find('image').props.onLoad()
  await Vue.nextTick()
  assert.equal(loaded(h.find('image')), true)
  assert.equal(h.find('audio-lines'), undefined)
  h.dispose()
})

test('late events from a replaced source do not reveal or fail the current cover', async () => {
  const h = mount('/cover-a.jpg')
  const earlier = h.find('image')
  h.props.src = '/cover-b.jpg'
  await Vue.nextTick()
  earlier.props.onLoad()
  earlier.props.onError()
  await Vue.nextTick()
  const current = h.find('image')
  assert.equal(current.props.src, '/cover-b.jpg')
  assert.equal(loaded(current), false)
  assert.ok(h.find('audio-lines'))
  current.props.onLoad()
  await Vue.nextTick()
  earlier.props.onError()
  await Vue.nextTick()
  assert.equal(loaded(h.find('image')), true)
  assert.equal(h.find('audio-lines'), undefined)
  h.dispose()
})

test('missing and cleared sources render only the placeholder', async () => {
  const h = mount(null)
  assert.ok(h.find('audio-lines'))
  assert.equal(h.find('image'), undefined)
  h.props.src = '/cover-a.jpg'
  await Vue.nextTick()
  h.find('image').props.onLoad()
  await Vue.nextTick()
  h.props.src = ''
  await Vue.nextTick()
  assert.ok(h.find('audio-lines'))
  assert.equal(h.find('image'), undefined)
  h.dispose()
})

const artwork = '/api/v1/artwork/12345678-1234-1234-1234-123456789abc'
test('cards request the sharp cover immediately and keep the preview until it loads', async () => {
  const h = mount(artwork)
  assert.deepEqual(h.allImages().map(i => i.props.src), [artwork + '?size=96', artwork + '?size=640'])
  h.find('image').props.onLoad()
  await Vue.nextTick()
  assert.deepEqual(h.allImages().map(i => i.props.src), [artwork + '?size=96', artwork + '?size=640'])
  assert.equal(loaded(h.allImages()[0]), true)
  assert.equal(loaded(h.allImages()[1]), false)
  h.allImages()[1].props.onLoad()
  await Vue.nextTick()
  assert.equal(loaded(h.allImages()[1]), true)
  assert.equal(h.allImages().length, 2, 'no original download after a rendition succeeds')
  h.dispose()
})

test('list covers stop after 96px and preserve unrelated query parameters', async () => {
  const h = mount(artwork + '?size=320&v=2#cover', { size: 96 })
  assert.equal(h.find('image').props.src, artwork + '?v=2&size=96#cover')
  h.find('image').props.onLoad()
  await Vue.nextTick()
  assert.equal(h.allImages().length, 1)
  h.dispose()
})

test('failed high resolution requests the original while preserving the loaded preview', async () => {
  const h = mount(artwork)
  h.find('image').props.onLoad()
  await Vue.nextTick()
  h.allImages()[1].props.onError()
  await Vue.nextTick()
  assert.equal(h.allImages().length, 2)
  assert.equal(loaded(h.allImages()[0]), true)
  assert.equal(h.allImages()[1].props.src, artwork)
  assert.equal(h.find('audio-lines'), undefined)
  h.allImages()[1].props.onLoad()
  await Vue.nextTick()
  assert.equal(loaded(h.allImages()[1]), true)
  h.dispose()
})

test('a slow preview cannot block either the sharp cover or its original fallback', async () => {
  const h = mount(artwork)
  h.allImages()[1].props.onError()
  await Vue.nextTick()
  assert.equal(h.allImages()[1].props.src, artwork)
  h.allImages()[1].props.onLoad()
  await Vue.nextTick()
  assert.equal(loaded(h.allImages()[1]), true)
  assert.equal(h.find('audio-lines'), undefined)
  h.dispose()
})

test('the preview remains visible when both the sharp cover and original fail', async () => {
  const h = mount(artwork)
  h.allImages()[0].props.onLoad()
  h.allImages()[1].props.onError()
  await Vue.nextTick()
  h.allImages()[1].props.onError()
  await Vue.nextTick()
  assert.equal(h.allImages().length, 1)
  assert.equal(loaded(h.find('image')), true)
  assert.equal(h.find('audio-lines'), undefined)
  h.dispose()
})

test('if both rendition requests fail, original can load and remain visible', async () => {
  const h = mount(artwork)
  h.find('image').props.onError()
  await Vue.nextTick()
  assert.equal(h.find('image').props.src, artwork + '?size=640')
  h.find('image').props.onError()
  await Vue.nextTick()
  assert.equal(h.find('image').props.src, artwork)
  h.find('image').props.onLoad()
  await Vue.nextTick()
  assert.equal(loaded(h.find('image')), true)
  h.dispose()
})

test('player upgrades to original; external URLs are never rewritten', async () => {
  const h = mount(artwork, { size: 0, eager: true })
  assert.equal(h.find('image').props['lazy-load'], false)
  h.find('image').props.onLoad()
  await Vue.nextTick()
  assert.equal(h.allImages()[1].props.src, artwork)
  h.props.src = 'https://example.com/art.jpg?size=20'
  await Vue.nextTick()
  assert.equal(h.allImages().length, 1)
  assert.equal(h.find('image').props.src, h.props.src)
  h.dispose()
})
