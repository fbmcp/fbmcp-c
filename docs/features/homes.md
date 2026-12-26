# Homes

Two things that are never mixed: what agencies **ask** (adverts, each home counted once) and what homes **went for** (a city's register, by area).

# Asking prices: adverts of several agencies counted once

Several agencies often advertise the same home. fbmcp-c finds these adverts and counts the home once. The stored rows and their totals are never changed: this is an extra layer over them.

```mermaid
flowchart LR
  rows[("row_segments<br/>one row per advert and day")] --> job["HomesJob<br/>HomeService"]
  job -- "facts, no names or links" --> ml["fbmcp-ml<br/>/v1/matching/link"]
  ml -- "scored pairs" --> job
  person(["Operator, by API"]) -- "same / different / not sure" --> op["/api/v1/homes"]
  op --> pg[("home_listings<br/>home_pairs<br/>home_markets")]
  job --> pg
  pg --> op
  op -- "totals per home" --> daph["daph<br/>Market homes"]
  pg --> ask["AskingPriceQueries"]
  greek["Homes/Places/athens.json<br/>thessaloniki.json"] --> ask
  ask -- "by area, similar homes" --> map["daph<br/>Map, a house's page"]
```

## Which workflows

Every workflow whose dataset has the preset `real-estate`, `dashboard.role: listings` and a `dashboard.currency`. One workflow is one agency. The currency is the market: adverts of two markets are never compared.

## What happens after a read

1. The job looks every `Homes:IntervalSeconds` for a complete read with new rows. A read that failed halfway is ignored, because it would make adverts look gone.
2. It copies each advert's facts of its latest day into `home_listings`. Fields marked `personal` are not copied. When an agency uses one listing code for several adverts of a day, the last one counts.
3. It sends the adverts that are online now to fbmcp-ml, with the model learned the first time, so the same facts always get the same score. The advert's link is not sent.
4. fbmcp-ml answers with pairs: `same`, or `possible`. The settings are the standard for homes in fbmcp-ml's README: size, price, floor, year, bathrooms and energy class must agree, and a building from 2015 on is never joined automatically, because its flats look identical on paper.
5. fbmcp-c joins the adverts and gives each home a number: the smallest number of its adverts.

An advert is online while its agency's latest read has it. It therefore stays in the count until that agency is read again.

## The rules for joining

- A person's answer always wins over the matching. "Not sure" keeps the two apart.
- Two adverts that are online at one agency at the same time are never joined automatically.
- An advert joins a home only when it was at least `possible` with every advert already in it.
- A link that breaks a rule is refused and marked as such. The rest of the home stays.
- A link stays when a price changes at one agency first. Only an answer or a conflict takes it away.
- Every join can be undone: taking the answer back gives the old homes again.

Without fbmcp-ml, or while it does not answer, the homes known so far stay and the totals still work. The job tries again every `Homes:RetryMinutes`, and the market's `note` says why it waits.

## Totals

- Only places to live in are homes. Adverts of plots, shops, offices and whole buildings are counted in `otherListings` and are in no other figure.
- A home's price is the middle one of its agencies' latest prices. Its region, area, type and bedrooms come from the advert seen first that says them.
- Homes without a price count as homes, but not in the prices.
- Homes for sale and for rent are always apart.
- These are asking prices. They are never mixed with the paid prices below.

## Asking prices by area

Athens and Thessaloniki have no open register, so their map shows what homes are offered for now. `AskingPriceQueries` answers in the same shape as the register does, and the city's `asking` says which of the two it is.

- A place file with `adverts` is such a city. The value is the region its homes are in, as `HomeFacts.Regions` names it.
- The file lists every place OpenStreetMap knows in the city, not only those with homes. An area shows as soon as it has homes, so a new one needs no work. See [One list per city](#one-list-per-city).
- When an agency's area is too wide to be one ("Athens", the file's `wide`), its neighbourhood is used. Homes that name neither count under "Other areas", without a figure.
- A name that is not in the list shows in the table under itself, with a figure from 10 homes, but not on the map.
- An area needs 10 homes for a figure, not 4: one odd advert moves an asking price more than a sale moves a register's.
- There is no change over time, no off-plan and no map of rents: the adverts are too few for them. Rents do stand beside a single home, for a year; weekly lets are left out.
- Studios, lofts, penthouses and duplexes are apartments; all other dwellings are houses. Homes whose advert does not say the type show only when no type is asked for. A studio has 0 bedrooms, whatever the agency wrote.
- Similar homes are found in the same four steps as below, `size` to `city`, among the homes online now.

Abu Dhabi has no place file: about 250 adverts, nearly all in four areas, are too few for a map.

## API

| Call | Who | What |
|---|---|---|
| `GET /api/v1/homes` | viewer | Per market: homes, adverts, shared homes, agencies with the day of their last read, and how many pairs were checked. |
| `GET /api/v1/homes/totals?market=&purpose=&groupBy=&region=` | viewer | Homes, price quartiles and the middle price per m² or sq ft. `purpose` is `sale` or `rent`; `groupBy` is `region`, `area`, `property_type` or `bedrooms`. |
| `GET /api/v1/homes/pairs?market=&state=&page=&pageSize=` | operator | Pairs with both adverts' facts. `state` is `joined`, `possible`, `answered` or `refused`. |
| `PUT /api/v1/homes/pairs/answer` | operator | Stores `same`, `different` or `unsure` for two adverts, or takes the answer back with `null`. Recorded in the activity log. |

daph uses the first two calls only: the portal shows no pairs and no single adverts. The other two are for loading answers and for measuring the matching. Viewers never get single adverts. The `possible` pairs come in a mixed but fixed order, so checking from the top checks a fair sample.

## Limits

- The Emirates agencies do not publish the year a home was built, so nothing is joined there and each advert counts as one home.
- fbmcp-ml takes at most 50,000 adverts and 5,000,000 compared pairs per market.

# Paid prices: a city's register by area

A city's register says what homes sold and rented for. fbmcp-c answers from the stored rows, so nothing extra is kept.

```mermaid
flowchart LR
  rows[("row_segments<br/>registered sales and rents")] --> q["AreaPriceQueries"]
  slot["workflow config<br/>slots.homes"] -- "which field says what" --> q
  places["Homes/Places/dubai.json<br/>areas, positions, coast"] --> q
  q --> areas["GET /homes/areas<br/>the map"]
  q --> compare["POST /homes/compare<br/>one home against similar ones"]
```

## Which workflows

Workflows with the preset `real-estate`, `dashboard.role` `sales` or `rents`, and the slot `dashboard.slots.homes`. The slot says how the register writes things, so another city needs a config and a place file, and no code:

| Key | What |
|---|---|
| `city` | The id of a file in `Homes/Places`. |
| `place`, `price`, `size` | The fields of the area, the price (a rent is for a year) and the size in m². |
| `rate` | The field of the price per m². Without it the rate is the middle price over the middle size: a few contracts carry absurd sizes that would spoil a sum. |
| `where` | What a row must say to be one home on the open market. For Dubai's rents: residential, one home in the contract, and new, because the law limits what a renewal may ask. |
| `types` | The register's words for `apartment` and `house`. |
| `bedrooms` | The register's words for 0 (studio) to 7. |
| `states` | The register's words for `ready` and `offplan`. |

## The places

`Homes/Places/{city}.json` holds the areas: the name people use, the register's name, other names, and a position. Al Barsha South Fourth, for example, is Jumeirah Village Circle. Every area of the register counts in the answers, also one without a position or missing from the file.

Positions and the coast come from OpenStreetMap, whose licence (ODbL) asks for a credit. The data comes from Dubai Land Department. The city's `credit` names both, and daph shows it as one faint line.

## One list per city

Athens and Thessaloniki: the areas checked by hand plus all towns, suburbs, neighbourhoods and villages of OpenStreetMap, one entry per place. Dubai's register names every area itself, so its list holds the register's areas only.

**Reading a name** (`PlaceNames`, `HomePlaces.Named`): every spelling of a Greek name gets one form, from Greek or Latin letters: Παγκράτι, Pangrati and Pagkrati are the same. Two names are one place only when their forms are equal, never when they are merely alike. A place's own name comes before another place's other name. When several places share a name, the advert's region chooses (`parts`: the regions' names and the box each lies in); if it cannot, the home gets no place. The region never overrules a name that only one place has: agencies are loose with regions.

**Filling the list:** `dotnet run --project tools/PlaceLists -- build athens` asks OpenStreetMap once and adds what is missing. Entries already there keep their id, name and position, because users' houses point to the ids. Running it again changes nothing. The server itself never goes online for this. Place names hardly change, so once a year is plenty.

**Checking the rules:** `-- check athens` hides every checked place and says whether its names find it again. On 2026-12-25: Athens 107 of 154 spellings found, 2 in a smaller place that the list counts to its neighbour, 8 unclear, 37 not in OpenStreetMap; Thessaloniki 38 of 63, 1 wrong (Mikra: agencies mean the municipality, the map a neighbourhood), 1 unclear, 23 not there. Localities and stations were tried too and only added mistakes.

## Similar homes

The comparison takes the closest group that has at least 10 homes of the last 12 months, and says which one in `level`:

1. `size`: same area, type, bedrooms, and a size within 20%.
2. `bedrooms`: the same, of any size.
3. `type`: same area and type.
4. `city`: same type and bedrooms, anywhere in the city.

- Sales are of ready homes only: off-plan prices are another market.
- A house's rent is never compared by size. The rents register measures houses differently from the sales register (a 4-bedroom house is 366 m² in one and 262 m² in the other). Apartments agree.
- `since` sets the year around the purchase day against the last 12 months. It is missing when the two would overlap.
- The question holds only the place, type, bedrooms, size and purchase day. The home is not stored, and fbmcp-c never learns whose it is.

## What the figures can and cannot say

- An area with fewer than 4 homes has a count and no figures. A change needs 10 homes on each side.
- Middle values come from sketches in steps of about 2%. A change under 3% may be none, and daph calls it steady.
- The middle price also moves when other homes are sold: one new luxury tower lifts a small area.
- The 12 months end on the last day with rows, never after today: rent contracts may start later.

## API

| Call | Who | What |
|---|---|---|
| `GET /api/v1/homes/places` | viewer | The cities with their areas, coast, credit, and which prices there are (`sale`, `rent`), and whether they are `asking` prices. |
| `GET /api/v1/homes/areas?city=&kind=&type=&state=&bedrooms=` | viewer | Per area: homes, middle price, price per m², change against the 12 months before. Kept in memory until new rows arrive. For an asking city: the homes online now, without `state` and change. |
| `POST /api/v1/homes/compare` | viewer | Similar homes sold and rented, or offered now in an asking city: quartiles, the group used and its size. |
