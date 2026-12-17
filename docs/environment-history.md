# Environmental history

The environmental history reader summarizes stored observations in a half-open UTC window. The start is inclusive and the end is exclusive. A window must be positive and no longer than 31 days. The result gives one window summary and one summary per intersecting UTC calendar day for each collected metric. A day intersecting the window uses only observations inside the window.

| Metric | Unit | Stored source |
| --- | --- | --- |
| Indoor temperature | °C | Enabled SmartThings temperature points |
| Outdoor temperature | °C | Enabled SMHI station temperature observations |
| Precipitation | mm | Enabled SMHI station hourly precipitation observations |
| Weather condition | | No observed condition series stored |
| Outdoor humidity | % | Enabled SMHI station relative humidity observations |
| Sea-level air pressure | hPa | Enabled SMHI station sea-level air pressure observations |
| Wind speed | m/s | Enabled SMHI station wind-speed observations |
| Power | W | Enabled SmartThings power meters |
| Energy | kWh | Enabled SmartThings cumulative energy meters |

Historical SmartThings temperature points use the home sensor convention. Device placement is not recorded. All results combine stored observations from eligible points for each metric. The reader converts Fahrenheit to Celsius, kilowatts to watts, and watt-hours to kilowatt-hours. Unknown units are omitted. Units are stored on points and may reflect a later configuration change rather than the unit originally used for an older row. The response exposes no device, station or component identifiers, names, credentials, or raw provider payloads. Forecasts, HomeOps simulated measurements and unrelated kinds are excluded.

`observed` means the result has at least one stored reading for the metric. `no-observations` means the collected metric has no reading in the result. `not-collected` means HomeOps lacks an observed series for that metric. Empty summaries use a zero sample count and null numeric values. A measured zero is retained. The summaries give the observed count, first and last observation times, minimum, maximum and arithmetic mean. Averages weight each recorded row equally. SmartThings stores raw changes, using the provider timestamp when present and the collection time otherwise. It can have long gaps even while a sensor is working, and the summaries have no carry-forward or time-weighted values.

The reader processes up to 200,000 candidate rows from the eligible sources and kinds, in point and timestamp order. `truncated` indicates that the result covers only part of the stored data in the requested window. A shorter window can recover omitted observations.

Precipitation totals sum observed hourly amounts whose provider timestamps fall inside the summary window. An hourly amount can represent time before the window boundary. The total is a subtotal when intervals are missing or ingestion started during the window. The count shows how many observations contributed. Totals are suppressed when more than one station point contributes to the same summary.

Energy summaries include an observed counter increase and the number of comparable intervals. Each interval pairs adjacent stored timestamps of the same meter inside the requested window. Identical readings at one timestamp supply one endpoint. Conflicting readings at the same timestamp and negative counter values break continuity. A decrease starts a fresh baseline and supplies no increase for that interval. Daily summaries only count pairs whose endpoints are on the same UTC day. The window summary can include additional pairs across midnight. A null increase means there were no comparable intervals. Unrecorded resets, missing endpoints and SmartThings change-only storage can limit coverage. Power readings do not fill gaps in meter history.
