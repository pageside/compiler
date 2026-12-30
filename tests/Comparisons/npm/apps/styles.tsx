import createCache from '@emotion/cache'
import { CacheProvider, css, Global, keyframes } from '@emotion/react'
import styled from '@emotion/styled'
import { renderToString } from 'react-dom/server.browser'
import styledComponents, { createGlobalStyle, css as css2, keyframes as keyframes2, ServerStyleSheet, ThemeProvider } from 'styled-components'

const spin = keyframes`from { rotate: 0deg } to { rotate: 360deg }`
const Title = styled.h1<{ big?: boolean }>`
  font-size: ${p => p.big ? 40 : 20}px;
  animation: ${spin} 1s infinite;
  @media (min-width: 40em) { & > a:hover, .dark & { color: red; } }
  display: flex; user-select: none;
`
const Small = styled(Title, { shouldForwardProp: name => name !== 'big' })({ lineHeight: 1, '&::before': { content: '"→"' } })
const fade = keyframes2`0% { opacity: 0; } 50.5% { opacity: .5 }`
const Box = styledComponents.div.attrs({ role: 'group' })<{ $wide: boolean }>`
  width: ${p => p.$wide ? '100%' : 'auto'}; color: ${p => (p.theme as { color: string }).color};
  ${p => p.$wide && css2`animation: ${fade} 2s; &:nth-child(2n + 1) { margin: 0 }`}
  // Not in the CSS.
  @supports (display: grid) { ${() => Inner} + ${() => Inner} { gap: 1px } }
`
const Inner = styledComponents(Box)`padding: calc(1px + 2%); background: url(data:image/png;base64,AA//BB==)`
const All = createGlobalStyle`body { margin: 0; ${{ fontSize: 12, backgroundColor: 'red' }} }`

const sheet = new ServerStyleSheet()
html = renderToString(
  <CacheProvider value={createCache({ key: 'e' })}>
    <Global styles={css`html { color: blue; a { b: c } }`} /><Title big><a>Big</a></Title><Small big>Small</Small><p css={undefined}>None</p>
    {sheet.collectStyles(<ThemeProvider theme={{ color: 'green' }}><All /><Box $wide><Inner $wide={false}>In</Inner><Inner $wide as="section">In</Inner></Box></ThemeProvider>)}
  </CacheProvider>,
) + sheet.getStyleTags()
