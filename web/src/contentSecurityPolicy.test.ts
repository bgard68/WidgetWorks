import { describe, expect, it } from 'vitest'
import config from '../public/staticwebapp.config.json'
import indexHtml from '../index.html?raw'

/**
 * The hosting headers are a config file, so nothing compiles or renders them: a typo here is only
 * ever seen as a blank Google button, or not seen at all because the policy quietly got wider.
 *
 * Pinned in full on purpose. Any change to what the live page may load should have to be made twice.
 */
describe('Content-Security-Policy', () => {
  const policy = config.globalHeaders['Content-Security-Policy']
  const directives = Object.fromEntries(
    policy.split(';').map((part) => {
      const [name, ...sources] = part.trim().split(/\s+/)
      return [name, sources]
    }),
  )

  it('allows exactly these sources', () => {
    expect(directives).toEqual({
      'default-src': ["'self'"],
      // The one script that is not ours. A bare host here would allow every script Google serves
      // from it, and an old endpoint of that kind has been used to get around policies like this.
      'script-src': ["'self'", 'https://accounts.google.com/gsi/client'],
      // The sign-in script adds this stylesheet to our page; without it the button loses its styling.
      'style-src': ["'self'", "'unsafe-inline'", 'https://accounts.google.com/gsi/style'],
      // data: is the favicon and the select arrow. The Google hosts stay because its script can
      // put a profile picture in our page.
      'img-src': ["'self'", 'data:', 'https://accounts.google.com', 'https://*.googleusercontent.com'],
      'connect-src': ["'self'", 'https://REPLACE_API_ORIGIN', 'https://accounts.google.com/gsi/'],
      'frame-src': ['https://accounts.google.com/gsi/'],
      'font-src': ["'self'"],
      'object-src': ["'none'"],
      'base-uri': ["'self'"],
      'form-action': ["'self'"],
      'frame-ancestors': ["'none'"],
    })
  })

  it('states each directive once, since a browser ignores a repeat', () => {
    expect(policy.split(';')).toHaveLength(Object.keys(directives).length)
  })

  it('keeps the placeholder the deploy replaces with the API address', () => {
    // deploy-web.yml and Provision.ps1 both search for this exact text.
    expect(policy.split('https://REPLACE_API_ORIGIN')).toHaveLength(2)
  })

  it('is not relied on to allow an inline script, because the page has none', () => {
    const scripts = [...new DOMParser().parseFromString(indexHtml, 'text/html').querySelectorAll('script')]

    expect(scripts).not.toHaveLength(0)
    expect(scripts.filter((s) => !s.src || s.textContent)).toEqual([])
  })
})
