import { Accordion, AccordionDetails, AccordionSummary, Alert, AppBar, Avatar, Button, Card, CardContent, Checkbox, Chip, createTheme, CssBaseline, FormControlLabel, Grid, LinearProgress, List, ListItem, ListItemText, Pagination, Rating, Slider, Stack, Switch, Tab, Table, TableBody, TableCell, TableHead, TableRow, Tabs, TextField, ThemeProvider, Toolbar, Typography } from '@mui/material'
import { styled } from '@mui/material/styles'
import { renderToString } from 'react-dom/server.browser'

const theme = createTheme({ palette: { primary: { main: '#0a7' }, mode: 'dark' }, shape: { borderRadius: 9 }, breakpoints: { values: { xs: 0, sm: 500, md: 800, lg: 1100, xl: 1500 } } })
const Box = styled('div', { shouldForwardProp: name => name !== 'wide' })<{ wide?: boolean }>(({ theme, wide }) => ({
  padding: theme.spacing(wide ? 4 : 1), [theme.breakpoints.up('md')]: { color: theme.palette.primary.light }, '&:hover > *': { opacity: .5 },
}))

html = renderToString(
  <ThemeProvider theme={theme}>
    <CssBaseline />
    <AppBar position="sticky"><Toolbar><Typography variant="h6" sx={{ flexGrow: 1, fontSize: { xs: 12, md: 20 } }}>Orders</Typography><Button color="inherit" href="/in">Log in</Button></Toolbar></AppBar>
    <Grid container spacing={{ xs: 1, md: 3 }}>{[1, 2, 3].map(n => <Grid key={n} size={{ xs: 12, md: 4 }}><Card raised={n > 1}><CardContent>{n}</CardContent></Card></Grid>)}</Grid>
    <Stack direction="row" spacing={2}><Avatar>Å</Avatar><Chip label="New" color="secondary" onDelete={() => {}} /><Rating value={3.5} precision={.5} readOnly /><Switch defaultChecked /></Stack>
    <TextField label="Name" helperText="Needed" error required multiline rows={3} /><FormControlLabel control={<Checkbox defaultChecked />} label="Yes" />
    <Slider defaultValue={[20, 37]} marks min={10} max={50} step={5} valueLabelDisplay="on" /><LinearProgress variant="determinate" value={42} />
    <Tabs value={1}><Tab label="One" /><Tab label="Two" disabled /></Tabs>
    <Accordion defaultExpanded><AccordionSummary>More</AccordionSummary><AccordionDetails><Alert severity="warning" variant="outlined">Look out</Alert></AccordionDetails></Accordion>
    <Table size="small"><TableHead><TableRow><TableCell sortDirection="asc">Name</TableCell></TableRow></TableHead><TableBody>{['a', 'b'].map(n => <TableRow key={n} hover selected={n === 'b'}><TableCell>{n}</TableCell></TableRow>)}</TableBody></Table>
    <List dense>{['x', 'y'].map(n => <ListItem key={n} divider><ListItemText primary={n} secondary={n.toUpperCase()} /></ListItem>)}</List>
    <Pagination count={12} page={6} siblingCount={0} /><Box wide>In it</Box>
  </ThemeProvider>,
)
