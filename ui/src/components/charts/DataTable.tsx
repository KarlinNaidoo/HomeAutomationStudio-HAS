/** Accessible table view of a chart's data. */
export function DataTable({ rows, valueLabel }: { rows: { label: string; value: string }[]; valueLabel: string }) {
  return (
    <div className="data-table">
      <table>
        <thead>
          <tr>
            <th scope="col">Time</th>
            <th scope="col">{valueLabel}</th>
          </tr>
        </thead>
        <tbody>
          {rows.map((r, i) => (
            <tr key={i}>
              <td>{r.label}</td>
              <td>{r.value}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  )
}
