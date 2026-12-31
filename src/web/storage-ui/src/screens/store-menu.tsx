import { ChevronDown, HardDrive } from "@untitledui/icons";
import { Button as AriaButton } from "react-aria-components";
import { Dropdown } from "@/components/base/dropdown/dropdown";
import { useGoToStore } from "@/lib/open-store";
import { useSession } from "@/lib/session-context";

/** Shows which store is open, and opens another one. */
export function StoreMenu() {
    const { account, stores } = useSession();
    const goToStore = useGoToStore();
    const label = (
        <>
            <span className="flex size-8 shrink-0 items-center justify-center rounded-lg bg-brand-solid text-white shadow-xs-skeuomorphic">
                <HardDrive aria-hidden="true" className="size-4.5" />
            </span>
            <span className="min-w-0 flex-1 truncate text-sm font-semibold text-primary">{account || "Storage"}</span>
        </>
    );
    if (stores.length < 2) return <p className="flex w-full items-center gap-2.5 p-1.5">{label}</p>;
    return (
        <Dropdown.Root>
            <AriaButton
                aria-label={`Store ${account}`}
                className="flex w-full cursor-pointer items-center gap-2.5 rounded-lg p-1.5 text-left outline-focus-ring transition duration-100 ease-linear hover:bg-primary_hover focus-visible:outline-2"
            >
                {label}
                <ChevronDown aria-hidden="true" className="size-4 shrink-0 text-fg-quaternary" />
            </AriaButton>
            <Dropdown.Popover placement="bottom left">
                <Dropdown.Menu aria-label="Stores" selectionMode="single" selectedKeys={[account]}>
                    {stores.map((store) => (
                        <Dropdown.Item key={store.name} id={store.name} textValue={store.name} onAction={() => store.name !== account && goToStore(store)}>
                            {store.name}
                        </Dropdown.Item>
                    ))}
                </Dropdown.Menu>
            </Dropdown.Popover>
        </Dropdown.Root>
    );
}
