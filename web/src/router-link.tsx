import { forwardRef, type AnchorHTMLAttributes } from 'react'
import { Link } from 'react-router'

/** Lets Astryx components (SideNavItem, ListItem, Button with href) navigate client-side. */
export const RouterLink = forwardRef<HTMLAnchorElement, AnchorHTMLAttributes<HTMLAnchorElement>>(
  function RouterLink({ href, ...rest }, ref) {
    const external = href !== undefined && /^[a-z][a-z0-9+.-]*:/i.test(href)
    if (!href || external) return <a ref={ref} href={href} {...rest} />
    return <Link ref={ref} to={href} {...rest} />
  },
)
