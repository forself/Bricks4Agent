/**
 * ComponentFactory
 * 負責維護元件註冊表並提供實例化方法。
 */

// 1. Viz Components
import {
    BarChart,
    CanvasMap,
    FlameChart,
    HierarchyChart,
    LeafletMap,
    LineChart,
    MapEditor,
    MapEditorV2,
    OrgChart,
    PieChart,
    RelationChart,
    RoseChart,
    Sparkline,
    SankeyChart,
    SunburstChart,
    TimelineChart,
    OSMMapEditor,
    TGOSMapEditor,
    HeatmapChart,
    ScatterChart,
    ClusterGraph,
    DrawingBoard,
    WebPainter,
    QrCode,
    Barcode
} from '../viz/index.js';

// 2. Layout Components
import {
    DataTable,
    DocumentWall,
    FormDesigner,
    FormRow,
    FunctionMenu,
    InfoPanel,
    PanelManager,
    PhotoWall,
    SideMenu,
    Stepper,
    TabContainer,
    WorkflowPanel
} from '../layout/index.js';

// 3. Form Components
import {
    BatchUploader,
    Checkbox,
    CommandComposer,
    DatePicker,
    Dropdown,
    FileInput,
    FormField,
    MultiSelectDropdown,
    NumberInput,
    Radio,
    SearchForm,
    Slider,
    TextArea,
    TextInput,
    TimePicker,
    ToggleSwitch
} from '../form/index.js';

// 4. Input Components (Advanced)
import {
    AddressInput,
    AddressListInput,
    ChainedInput,
    DateTimeInput,
    ListInput,
    OrganizationInput,
    PersonInfoList,
    PhoneListInput,
    SocialMediaList,
    StudentInput
} from '../input/index.js';

// 5. Common Components
import {
    ActionButton,
    AuthButton,
    Badge,
    BasicButton,
    Breadcrumb,
    ButtonGroup,
    ColorPicker,
    Disclosure,
    NativeDialog,
    SimpleDialog,
    Divider,
    DownloadButton,
    EditorButton,
    FeatureCard,
    Icon,
    ImageViewport,
    Splitter,
    ImageViewer,
    LoadingSpinner,
    Notification,
    Pagination,
    PhotoCard,
    Progress,
    SortButton,
    Tag,
    Tooltip,
    TreeList,
    UploadButton
} from '../common/index.js';

// 6. Social Components
import {
    Avatar,
    ConnectionCard,
    FeedCard,
    StatCard,
    Timeline
} from '../social/index.js';

// 7. Editor Components
import { WebTextEditor } from '../editor/index.js';

// 8. Data Components
import { RegionMap } from '../data/index.js';

// 8b. Analytics 統計複合件
import { DataExplorer } from '../analytics/index.js';

// 9. Library expansion — foundation atoms + retrieval/list composites (common)
import {
    Alert,
    CardGrid,
    CodeBlock,
    DescriptionList,
    DropdownMenu,
    EmptyState,
    FilterBar,
    Heading,
    Link,
    List,
    MediaPlayer,
    ResultList,
    Skeleton,
    StatGrid,
    StepIndicator,
    Text
} from '../common/index.js';

// 10. Library expansion — form composites
import {
    Form,
    Rating,
    TagInput,
} from '../form/index.js';

// 11. Library expansion — layout
import { EditableTable } from '../layout/index.js';

// 12. Library expansion — sections (区段複合)
import {
    BannerSection,
    ContentSection,
    PageFooter,
    PageHeader
} from '../sections/index.js';

// 13. 通用元件擴充（2026-09）
import {
    TimeGrid,
    DataGrid,
    ImportWizard,
    PrintLayout,
} from '../layout/index.js';
import {
    RemoteSelect,
    DateRangePicker,
    TimeRangePicker,
    Transfer,
    ConditionBuilder,
} from '../form/index.js';
import {
    DateTimeRangePicker,
} from '../input/index.js';
import {
    Popover,
    Countdown,
    IssueList,
    ApprovalTimeline,
    NotificationCenter,
    ConflictNotice,
} from '../common/index.js';

export class ComponentFactory {
    static registry = {
        // Viz
        'BarChart': BarChart,
        'CanvasMap': CanvasMap,
        'FlameChart': FlameChart,
        'HierarchyChart': HierarchyChart,
        'LeafletMap': LeafletMap,
        'LineChart': LineChart,
        'MapEditor': MapEditor,
        'MapEditorV2': MapEditorV2,
        'OrgChart': OrgChart,
        'PieChart': PieChart,
        'RelationChart': RelationChart,
        'RoseChart': RoseChart,
        'Sparkline': Sparkline,
        'SankeyChart': SankeyChart,
        'SunburstChart': SunburstChart,
        'TimelineChart': TimelineChart,
        'OSMMapEditor': OSMMapEditor,
        'TGOSMapEditor': TGOSMapEditor,
        'HeatmapChart': HeatmapChart,
        'ScatterChart': ScatterChart,
        'ClusterGraph': ClusterGraph,
        'DrawingBoard': DrawingBoard,
        'WebPainter': WebPainter,
        'QrCode': QrCode,
        'Barcode': Barcode,

        // Layout
        'DataTable': DataTable,
        'DocumentWall': DocumentWall,
        'FormDesigner': FormDesigner,
        'FormRow': FormRow,
        'FunctionMenu': FunctionMenu,
        'InfoPanel': InfoPanel,
        'PanelManager': PanelManager,
        'PhotoWall': PhotoWall,
        'SideMenu': SideMenu,
        'Stepper': Stepper,
        'TabContainer': TabContainer,
        'WorkflowPanel': WorkflowPanel,

        // Form
        'BatchUploader': BatchUploader,
        'Checkbox': Checkbox,
        'CommandComposer': CommandComposer,
        'DatePicker': DatePicker,
        'Dropdown': Dropdown,
        'FileInput': FileInput,
        'FormField': FormField,
        'MultiSelectDropdown': MultiSelectDropdown,
        'NumberInput': NumberInput,
        'Radio': Radio,
        'SearchForm': SearchForm,
        'Slider': Slider,
        'TextArea': TextArea,
        'TextInput': TextInput,
        'TimePicker': TimePicker,
        'ToggleSwitch': ToggleSwitch,

        // Input
        'AddressInput': AddressInput,
        'AddressListInput': AddressListInput,
        'ChainedInput': ChainedInput,
        'DateTimeInput': DateTimeInput,
        'ListInput': ListInput,
        'OrganizationInput': OrganizationInput,
        'PersonInfoList': PersonInfoList,
        'PhoneListInput': PhoneListInput,
        'SocialMediaList': SocialMediaList,
        'StudentInput': StudentInput,

        // Common
        'ActionButton': ActionButton,
        'AuthButton': AuthButton,
        'Badge': Badge,
        'BasicButton': BasicButton,
        'Breadcrumb': Breadcrumb,
        'ButtonGroup': ButtonGroup,
        'ColorPicker': ColorPicker,
        'Disclosure': Disclosure,
        'NativeDialog': NativeDialog,
        'SimpleDialog': SimpleDialog,
        'Divider': Divider,
        'DownloadButton': DownloadButton,
        'EditorButton': EditorButton,
        'FeatureCard': FeatureCard,
        'Icon': Icon,
        'ImageViewport': ImageViewport,
        'Splitter': Splitter,
        'ImageViewer': ImageViewer,
        'LoadingSpinner': LoadingSpinner,
        'Notification': Notification,
        'Pagination': Pagination,
        'PhotoCard': PhotoCard,
        'Progress': Progress,
        'SortButton': SortButton,
        'Tag': Tag,
        'Tooltip': Tooltip,
        'TreeList': TreeList,
        'UploadButton': UploadButton,

        // Social
        'Avatar': Avatar,
        'ConnectionCard': ConnectionCard,
        'FeedCard': FeedCard,
        'StatCard': StatCard,
        'Timeline': Timeline,

        // Editor
        'WebTextEditor': WebTextEditor,

        // Data
        'RegionMap': RegionMap,

        // Analytics
        'DataExplorer': DataExplorer,

        // Foundation atoms (common)
        'Text': Text,
        'Heading': Heading,
        'Link': Link,
        'Skeleton': Skeleton,
        'MediaPlayer': MediaPlayer,
        'CodeBlock': CodeBlock,
        'Alert': Alert,
        'EmptyState': EmptyState,

        // Retrieval / list composites (common)
        'ResultList': ResultList,
        'List': List,
        'DescriptionList': DescriptionList,
        'FilterBar': FilterBar,
        'StatGrid': StatGrid,
        'CardGrid': CardGrid,
        'StepIndicator': StepIndicator,
        'DropdownMenu': DropdownMenu,

        // Form composites
        // 'Textarea' 別名已併入 TextArea(單一實作;import 層仍可用 Textarea 名稱)
        'Rating': Rating,
        'Form': Form,
        'TagInput': TagInput,

        // Layout
        'EditableTable': EditableTable,

        // Sections
        'PageHeader': PageHeader,
        'PageFooter': PageFooter,
        'BannerSection': BannerSection,
        'ContentSection': ContentSection,

        // 通用元件擴充（2026-09）
        'TimeGrid': TimeGrid,
        'DataGrid': DataGrid,
        'ImportWizard': ImportWizard,
        'PrintLayout': PrintLayout,
        'RemoteSelect': RemoteSelect,
        'DateRangePicker': DateRangePicker,
        'TimeRangePicker': TimeRangePicker,
        'Transfer': Transfer,
        'ConditionBuilder': ConditionBuilder,
        'DateTimeRangePicker': DateTimeRangePicker,
        'Popover': Popover,
        'Countdown': Countdown,
        'IssueList': IssueList,
        'ApprovalTimeline': ApprovalTimeline,
        'NotificationCenter': NotificationCenter,
        'ConflictNotice': ConflictNotice,
    };

    /**
     * 根據元件名稱取得類別
     * @param {string} name 
     * @returns {Class}
     */
    static getComponentClass(name) {
        const componentClass = this.registry[name];
        if (!componentClass) {
            console.warn(`[ComponentFactory] Component "${name}" not found in registry.`);
            return null;
        }
        return componentClass;
    }

    /**
     * 建立元件實例
     * @param {string} name - 元件名稱
     * @param {Object} options - 建構函式選項
     * @returns {Object} 元件實例
     */
    static create(name, options = {}) {
        const ComponentClass = this.getComponentClass(name);
        if (!ComponentClass) return null;
        
        try {
            return new ComponentClass(options);
        } catch (e) {
            console.error(`[ComponentFactory] Failed to instantiate "${name}":`, e);
            return null;
        }
    }

    /**
     * 註冊新元件
     * @param {string} name 
     * @param {Class} componentClass 
     */
    static register(name, componentClass) {
        this.registry[name] = componentClass;
    }
}
