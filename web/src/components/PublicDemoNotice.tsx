/**
 * Shown wherever the site asks for an email address, and on the guide that publishes the sign-ins.
 *
 * It says orders are visible, not which fields: how much of an address staff screens show is the
 * API's decision and can change, and this has to stay true whichever way that goes.
 */
export function PublicDemoNotice() {
  return (
    <p className="alert alert-info">
      This is a public demo. The staff sign-ins are published so that anyone can try the admin
      screens, which means other visitors can see the orders placed here. Please don&apos;t enter a
      real email address or other personal details. A made-up address such as jane@example.com
      works just as well.
    </p>
  )
}
